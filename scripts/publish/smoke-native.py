"""Run on a clean GitHub-hosted runner only. Never open an existing user's library."""
import hashlib
import os
import secrets
import shutil
import socket
import sqlite3
import subprocess
import sys
import time
import urllib.request
from contextlib import closing, contextmanager
from pathlib import Path

SEED = Path("docs/assets/seed/demo.db").resolve()


def check_db(db):
    with closing(sqlite3.connect(db.as_uri() + "?mode=ro", uri=True)) as con:
        assert con.execute("pragma integrity_check").fetchall() == [("ok",)]
        assert not con.execute("pragma foreign_key_check").fetchall()
        assert con.execute("select count(*) from Medias").fetchone() == (25,)
        assert con.execute("select count(*) from MediaFavorite").fetchone() == (18,)
        assert con.execute("select count(*) from PendingIdentifications").fetchone() == (4,)
        assert con.execute("select count(*) from MediaSources").fetchone() == (8,)
        assert con.execute("select count(*) from MediaSources where FileKey is not null or EntryFileKey is not null").fetchone() == (0,)


@contextmanager
def running(exe, env):
    p = subprocess.Popen([exe], env=env, cwd=exe.parent)
    try:
        yield p
    finally:
        if p.poll() is None:
            p.terminate()
            p.wait(timeout=30)


def ready(process, probe):
    for _ in range(120):
        if process.poll() is not None:
            raise RuntimeError(f"Early exit {process.returncode}")
        if probe():
            return
        time.sleep(0.5)
    raise TimeoutError("Application did not become ready")


def executable():
    return "NineKgTools.Desktop.exe" if os.name == "nt" else "NineKgTools.Desktop"


def desktop_home():
    if os.name == "nt":
        return Path(os.environ["LOCALAPPDATA"]) / "NineKgTools.Desktop"
    return Path.home() / "Library/Application Support/NineKgTools.Desktop"


def desktop(folder, portable, existing=False):
    exe = folder / executable()
    assert (folder / ".portable").exists() == portable
    home = folder / "data" if portable else desktop_home()
    db = home / "Database/database.db"
    if not existing:
        home.mkdir(parents=True, exist_ok=False)
        db.parent.mkdir()
        shutil.copyfile(SEED, db)

    for launch in (1, 2):
        with running(exe, os.environ) as process:
            ready(process, (home / "Config/config.yaml").is_file)
            # First launch exercises forwarding during startup, then after UI initialization.
            if launch == 2:
                time.sleep(5)
            for command in ("--show-main", "--quit"):
                assert process.poll() is None, process.returncode
                subprocess.run([exe, command], cwd=folder, timeout=60, check=True)
            assert process.wait(timeout=60) == 0
        check_db(db)
        print(f"Passed desktop startup {launch}, IPC, clean exit and database checks")


    if not portable and not existing:
        shutil.move(home, Path("publish").resolve() / "native-data")


def install(package):
    if os.name == "nt":
        log = package.with_suffix(".log")
        result = subprocess.run(["msiexec", "/i", package, "/qn", "/norestart", "/l*v", log], timeout=180)
        if result.returncode:
            for line in log.read_text(encoding="utf-16", errors="replace").splitlines():
                if "error " in line.lower() or "return value 3" in line.lower():
                    print(line[:180])
            result.check_returncode()
        roots = (Path(os.environ["LOCALAPPDATA"]), Path(os.environ["ProgramFiles"]),
                 Path(os.environ["ProgramFiles(x86)"]), Path(os.environ["LOCALAPPDATA"]) / "Programs")
        executables = [exe for root in roots for app in root.glob("NineKg*")
                       for exe in app.rglob("NineKgTools.Desktop.exe")]
    else:
        subprocess.run(["sudo", "installer", "-pkg", package, "-target", "/"], timeout=180, check=True)
        executables = list(Path("/Applications").glob("NineKg*.app/Contents/MacOS/NineKgTools.Desktop"))
    assert len(executables) == 1, executables
    print("Installed", executables[0])
    return executables[0].parent


def upgrade(rid):
    # Pinned public desktop-v0.2.2 artifacts. Verify the digest before executing either installer.
    name, digest = {
        "osx-arm64": ("osx-arm64-Setup.pkg", "4fc35693a0197efb5192211f7f501d0796589adef3e9d217a07861c245ed74d2"),
        "osx-x64": ("osx-Setup.pkg", "97c305c1f388c1db17f87cd4245ff9de1ad957bc05d99b4c447b350358819e9e"),
        "win-x64": ("win.msi", "b62c55eb40ff134fc9c5e59f6df0e229d8c19ea76da0720a430402f82b7e8e40"),
    }[rid]
    filename = "NineKgToolsDesktop-" + name
    old = Path("publish").resolve() / filename
    url = "https://github.com/hphphp123321/NineKgTools/releases/download/desktop-v0.2.2/" + filename
    subprocess.run(["curl", "-fsSL", "--retry", "3", "--max-time", "180", "-o", old, url], check=True)
    with old.open("rb") as f:
        assert hashlib.file_digest(f, "sha256").hexdigest() == digest
    print("Verified desktop-v0.2.2", filename)
    previous = install(old)
    home = desktop_home()
    assert not home.exists()
    db = home / "Database/database.db"
    db.parent.mkdir(parents=True)
    shutil.copyfile(SEED, db)
    marker = secrets.token_hex(16)
    with closing(sqlite3.connect(db)) as con:
        con.execute("UPDATE Medias SET Summary=? WHERE Id=1", (marker,))
        con.commit()
    with running(previous / executable(), os.environ) as process:
        ready(process, (home / "Config/config.yaml").is_file)
        time.sleep(12)
        assert process.poll() is None
        subprocess.run([previous / executable(), "--quit"], cwd=previous, timeout=60, check=True)
        assert process.wait(timeout=60) == 0
    with closing(sqlite3.connect(db.as_uri() + "?mode=ro", uri=True)) as con:
        assert "FileKey" not in {row[1] for row in con.execute("PRAGMA table_info(MediaSources)")}
    print("Previous release opened and closed the legacy library")
    installed = install(Path("Releases").resolve() / filename)
    dll = "NineKgTools.Desktop.dll"
    assert (installed / dll).read_bytes() == (Path("publish/native") / dll).read_bytes()
    desktop(installed, False, existing=True)
    with closing(sqlite3.connect(db.as_uri() + "?mode=ro", uri=True)) as con:
        assert con.execute("SELECT Summary FROM Medias WHERE Id=1").fetchone() == (marker,)
    print("In-place installer upgrade preserved the edited record")


def web(folder):
    env = dict(os.environ, NT_USER="smoke", NT_PASSWORD=secrets.token_hex(24))
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    config = Path("Config/config.example.yaml").read_text(encoding="utf-8")
    config = config.replace("web_host: 0.0.0.0", "web_host: 127.0.0.1").replace("web_port: 23333", f"web_port: {port}")
    assert "web_host: 127.0.0.1" in config
    (folder / "Config").mkdir()
    (folder / "Config/config.yaml").write_text(config, encoding="utf-8")
    (folder / "Database").mkdir()
    db = folder / "Database/database.db"
    shutil.copyfile(SEED, db)
    client = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def healthy():
        try:
            with client.open(f"http://127.0.0.1:{port}/healthz", timeout=1) as response:
                return response.read() == b"Healthy"
        except OSError:
            return False

    for launch in (1, 2):
        with running(folder / "NineKgTools.Web.exe", env) as process:
            ready(process, healthy)
            check_db(db)
        print(f"Passed Windows Web startup {launch}, health and database checks")


if __name__ == "__main__":
    if not __debug__ or os.getenv("QUALIFICATION_RUNNER") != "github-hosted" or os.getenv("GITHUB_ACTIONS") != "true":
        raise SystemExit("Requires an isolated GitHub-hosted runner with Python assertions enabled")
    mode, directory = sys.argv[1:]
    root = Path(directory).resolve()
    if mode == "upgrade":
        upgrade(directory)
    elif mode == "web":
        web(root)
    elif mode in ("desktop", "portable"):
        desktop(root, mode == "portable")
    else:
        raise SystemExit("Expected desktop, portable, web or upgrade")
