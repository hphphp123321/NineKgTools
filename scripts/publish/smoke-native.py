"""Run on a clean GitHub-hosted runner only. Never open an existing user's library."""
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


def desktop(folder, portable):
    exe = folder / ("NineKgTools.Desktop.exe" if os.name == "nt" else "NineKgTools.Desktop")
    assert (folder / ".portable").exists() == portable
    if portable:
        home = folder / "data"
    elif os.name == "nt":
        home = Path(os.environ["LOCALAPPDATA"]) / "NineKgTools.Desktop"
    else:
        home = Path.home() / "Library/Application Support/NineKgTools.Desktop"
    home.mkdir(parents=True, exist_ok=False)
    db = home / "Database/database.db"
    db.parent.mkdir()
    shutil.copyfile(SEED, db)

    for launch in (1, 2):
        with running(exe, os.environ) as process:
            ready(process, (home / "Config/config.yaml").is_file)
            time.sleep(5)
            for command in ("--show-main", "--quit"):
                assert process.poll() is None, process.returncode
                subprocess.run([exe, command], cwd=folder, timeout=60, check=True)
            assert process.wait(timeout=60) == 0
        check_db(db)
        print(f"Passed desktop startup {launch}, IPC, clean exit and database checks")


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
    if mode == "web":
        web(root)
    elif mode in ("desktop", "portable"):
        desktop(root, mode == "portable")
    else:
        raise SystemExit("Expected desktop, portable or web")
