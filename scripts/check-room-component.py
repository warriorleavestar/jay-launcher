"""Install Jay's pinned room component and exchange data through a local two-player room."""
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import time


def free_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def wait_line(process, path, prefix, timeout=45):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
            if line.startswith(prefix):
                return line[len(prefix):]
        if process.poll() is not None:
            break
        time.sleep(0.25)
    # The raw output contains a room credential, so keep it out of build logs.
    raise RuntimeError(f"Timed out waiting for {prefix.strip()} (exit {process.poll()})")


def check(cli):
    with tempfile.TemporaryDirectory() as folder:
        root = Path(folder)
        env = dict(os.environ, AMBER_DATA_DIR=folder)
        cmd = ["dotnet", str(cli)]
        subprocess.run([*cmd, "lan-setup"], env=env, timeout=240, check=True)
        listen = f"tcp://127.0.0.1:{free_port()}"
        host_log, guest_log = root / "host.log", root / "guest.log"
        with host_log.open("wb") as host_out, guest_log.open("wb") as guest_out:
            host = subprocess.Popen([*cmd, "lan-host", str(free_port()), "--peer", "none",
                                     "--listen", listen, "--echo", "--seconds", "65"],
                                    env=env, stdout=host_out, stderr=subprocess.STDOUT)
            guest = None
            try:
                room = wait_line(host, host_log, "ROOM ")
                guest = subprocess.Popen([*cmd, "lan-join", room, "--peer", listen,
                                          "--seconds", "55", "--probe", "3"],
                                         env=env, stdout=guest_out, stderr=subprocess.STDOUT)
                result = wait_line(guest, guest_log, "PROBE ")
                if not result.rstrip().endswith("True"):
                    raise RuntimeError("The returned room payload differs")
                print("Two Jay peers exchanged and verified 8 MiB through the game port.")
            finally:
                for proc in (guest, host):
                    if proc is not None and proc.poll() is None:
                        proc.terminate()
                        proc.wait(timeout=10)


if __name__ == "__main__":
    check(Path(sys.argv[1]).resolve())
