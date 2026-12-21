"""Run on a clean GitHub-hosted runner only. Never open an existing user's library."""
import hashlib
import os
import re
import secrets
import shutil
import socket
import sqlite3
import subprocess
import sys
import tempfile
import time
import urllib.parse
import urllib.request
from contextlib import closing, contextmanager
from pathlib import Path

SEED = Path("docs/assets/seed/demo.db").resolve()


def check_db(db, *, legacy=False):
    with closing(sqlite3.connect(db.as_uri() + "?mode=ro", uri=True)) as con:
        assert con.execute("pragma integrity_check").fetchall() == [("ok",)]
        assert not con.execute("pragma foreign_key_check").fetchall()
        assert con.execute("select count(*) from Medias").fetchone() == (25,)
        assert con.execute("select count(*) from MediaFavorite").fetchone() == (18,)
        assert con.execute("select count(*) from PendingIdentifications").fetchone() == (4,)
        assert con.execute("select count(*) from MediaSources").fetchone() == (8,)
        if legacy:
            columns = {row[1] for row in con.execute("PRAGMA table_info(MediaSources)")}
            assert columns.isdisjoint({"FileKey", "EntryFileKey"})
            return
        assert con.execute("select count(*) from MediaSources where FileKey is not null or EntryFileKey is not null").fetchone() == (0,)


def report_startup_errors(lines):
    # Keep authentication material, app settings and normal startup chatter out of CI logs.
    for line in lines.splitlines():
        if re.search(r"Exception|^ +at NineKgTools\.|\[FATL\]|桌面端启动失败", line):
            print(line[:350])


@contextmanager
def running(exe, env):
    # Windows GUI executables need explicit standard handles for startup diagnostics.
    with tempfile.TemporaryFile() as log:
        p = subprocess.Popen([exe], env=env, cwd=exe.parent, stdout=log, stderr=subprocess.STDOUT)
        try:
            yield p
        except BaseException:
            log.seek(0)
            report_startup_errors(log.read().decode("utf-8", errors="replace"))
            raise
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
            if launch == 2 or existing:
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
        trace = log.read_text(encoding="utf-16", errors="replace").splitlines()
        if result.returncode:
            for line in trace:
                if "error " in line.lower() or "return value 3" in line.lower():
                    print(line[:180])
            result.check_returncode()
        # WiX chooses the installation root based on user scope, publisher and product.
        # Discover the actual target directories from Windows Installer's verbose log.
        targets = set()
        for line in trace:
            match = re.search(r"Property\([SC]\): \S+ = ([A-Za-z]:\\.*)", line)
            if match and "ninekg" in match[1].lower():
                targets.add(Path(match[1].strip()))
        candidates = {folder / sub / executable() for folder in targets for sub in ("", "current")}
        executables = [path for path in candidates if path.is_file() and not path.is_relative_to(Path.cwd())]
        if not executables:
            roots = ("LOCALAPPDATA", "ProgramFiles", "ProgramFiles(x86)", "APPDATA", "PROGRAMDATA")
            executables = [exe for key in roots for exe in Path(os.environ[key]).rglob(executable())
                           if not exe.is_relative_to(Path.cwd()) and not exe.is_relative_to(Path(os.environ["TEMP"]))]
    else:
        subprocess.run(["sudo", "installer", "-pkg", package, "-target", "/"], timeout=180, check=True)
        executables = list(Path("/Applications").glob("NineKg*.app/Contents/MacOS/NineKgTools.Desktop"))
    assert len(executables) == 1, executables
    exe = executables[0]
    print("Installed", exe)

    def active():
        if os.name == "nt":
            tasks = subprocess.check_output(["tasklist", "/fi", f"IMAGENAME eq {exe.name}", "/fo", "csv", "/nh"])
            return exe.name.encode() in tasks
        commands = subprocess.check_output(["ps", "-axww", "-o", "command="], text=True)
        return any(cmd == str(exe) or cmd.startswith(str(exe) + " ") for cmd in commands.splitlines())

    # Some installers start the application themselves. Let that first launch finish
    # before starting an independently observed process against the same database.
    time.sleep(5)
    if active():
        print("Waiting for the installer-launched instance")
        time.sleep(12)
        subprocess.run([exe, "--quit"], cwd=exe.parent, timeout=60, check=True)
        for _ in range(60):
            if not active():
                break
            time.sleep(1)
        assert not active(), "Installer-launched instance did not stop"
    return exe.parent


def check_legacy(previous, db, marker):
    with running(previous / executable(), os.environ) as process:
        ready(process, (desktop_home() / "Config/config.yaml").is_file)
        time.sleep(12)
        assert process.poll() is None
        subprocess.run([previous / executable(), "--quit"], cwd=previous, timeout=60, check=True)
        assert process.wait(timeout=60) == 0
    check_db(db, legacy=True)
    with closing(sqlite3.connect(db.as_uri() + "?mode=ro", uri=True)) as con:
        assert con.execute("SELECT Summary FROM Medias WHERE Id=1").fetchone() == (marker,)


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
    # Prepare the legacy library before installation, including installers that auto-launch.
    db = desktop_home() / "Database/database.db"
    assert not db.exists()
    db.parent.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(SEED, db)
    marker = secrets.token_hex(16)
    with closing(sqlite3.connect(db)) as con:
        con.execute("UPDATE Medias SET Summary=? WHERE Id=1", (marker,))
        con.commit()
    previous = install(old)
    old_app = (previous / "NineKgTools.Desktop.dll").read_bytes()
    check_legacy(previous, db, marker)
    print("Previous release opened and closed the legacy library")

    # Follow the documented breaking-change procedure on the disposable runner.
    # The new host must reject the retired setting before touching the old database.
    config = desktop_home() / "Config/config.yaml"
    backup = Path(os.environ["RUNNER_TEMP"]) / "preupgrade"
    shutil.copytree(desktop_home(), backup)
    legacy = config.read_bytes()
    updated, removed = re.subn(rb"(?m)^  hangfire_path:[^\n]*(?:\n|$)", b"", legacy)
    assert removed == 1
    native = Path("publish/native").resolve()
    failed = subprocess.run([native / executable()], cwd=native, timeout=60)
    assert failed.returncode == 1, failed.returncode
    assert legacy == config.read_bytes()
    assert db.read_bytes() == (backup / "Database/database.db").read_bytes()
    print("Retired config rejected before migration; original files unchanged")
    config.write_bytes(updated)
    candidate = Path("Releases").resolve() / filename
    installed = install(candidate)
    assert (installed / "NineKgTools.Desktop.dll").read_bytes() != old_app
    # Windows Installer may silently skip individual DLLs with a lower file version.
    # A successful msiexec exit code and an updated main assembly are insufficient.
    dependencies = list(native.glob("*.dll"))
    assert (native / "NineKgTools.Desktop.dll") in dependencies
    differences = []
    for source in dependencies:
        target = installed / source.name
        if not target.is_file() or source.read_bytes() != target.read_bytes():
            differences.append(source.name)
    assert not differences, f"Installed dependencies missing or different: {differences}"
    print(f"Matched {len(dependencies)} installed DLLs with the candidate publish directory")
    try:
        desktop(installed, False, existing=True)
    except Exception:
        for log in sorted((desktop_home() / "Logs").glob("log-*.log"))[-2:]:
            report_startup_errors(log.read_text(encoding="utf-8", errors="replace"))
        raise
    with closing(sqlite3.connect(db.as_uri() + "?mode=ro", uri=True)) as con:
        assert con.execute("SELECT Summary FROM Medias WHERE Id=1").fetchone() == (marker,)
    assert config.read_bytes() == updated
    print("In-place installer upgrade preserved the edited record and prepared configuration")

    # Keep the migrated library separate. Installers may auto-start, so the old
    # config and database must be restored together before reinstalling 0.2.2.
    saved = backup.with_name("postupgrade")
    shutil.move(desktop_home(), saved)
    if os.name == "nt":
        subprocess.run(["msiexec", "/x", candidate, "/qn", "/norestart"], timeout=180, check=True)
    else:
        bundle = installed.parent.parent
        assert bundle == Path("/Applications/NineKgTools Desktop.app")
        subprocess.run(["sudo", "mv", bundle, backup.with_name("candidate.app")], timeout=60, check=True)
    assert not (installed / executable()).exists()
    shutil.copytree(backup, desktop_home())
    assert config.read_bytes() == legacy
    assert db.read_bytes() == (backup / "Database/database.db").read_bytes()
    restored = install(old)
    assert (restored / "NineKgTools.Desktop.dll").read_bytes() == old_app
    check_legacy(restored, db, marker)
    assert config.read_bytes() == legacy
    check_db(saved / "Database/database.db")
    print("Rollback to 0.2.2 preserved the legacy schema, configuration, edited record and migrated snapshot")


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
            form = urllib.parse.urlencode({"username": env["NT_USER"], "password": env["NT_PASSWORD"]})
            with client.open(f"http://127.0.0.1:{port}/api/auth/login", data=form.encode(), timeout=10) as login:
                assert login.status == 200 and login.headers.get("Set-Cookie")
            check_db(db)
        print(f"Passed Windows Web startup {launch}, health, login and database checks")


if __name__ == "__main__":
    if not __debug__ or os.getenv("QUALIFICATION_RUNNER") != "github-hosted" or os.getenv("GITHUB_ACTIONS") != "true":
        raise SystemExit("Requires an isolated GitHub-hosted runner with Python assertions enabled")
    sys.stdout.reconfigure(encoding="utf-8")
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
