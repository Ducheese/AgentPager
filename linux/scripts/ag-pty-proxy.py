#!/usr/bin/env python3
"""
AgentPager transparent PTY proxy for Linux Antigravity (agy).
Wraps interactive `agy` in a 1:1 raw PTY pass-through (preserving colors,
SIGWINCH resizes, mouse wheel, Kitty keyboard protocol, and IME UTF-8 input)
while exposing a user-private Unix Domain Socket at:
  $XDG_RUNTIME_DIR/agentpager-pty/<child_pid>.sock
so AgentPager Bridge can inject remote prompts cleanly without legacy TIOCSTI.
"""
import errno
import fcntl
import json
import os
import pty
import select
import selectors
import signal
import socket
import struct
import sys
import termios
import time
import tty


def get_winsize(fd):
    try:
        return fcntl.ioctl(fd, termios.TIOCGWINSZ, b"\x00" * 8)
    except OSError:
        return struct.pack("HHHH", 30, 120, 0, 0)


def set_winsize(fd, winsize):
    try:
        fcntl.ioctl(fd, termios.TIOCSWINSZ, winsize)
    except OSError:
        pass


def write_all(fd, data):
    view = memoryview(data)
    written = 0
    while written < len(view):
        try:
            n = os.write(fd, view[written:])
            if n <= 0:
                break
            written += n
        except BlockingIOError:
            time.sleep(0.005)
        except OSError:
            break


def should_passthrough_direct(cmd):
    # Only wrap interactive TUI sessions; non-interactive flags & subcommands exec directly.
    if not (os.isatty(sys.stdin.fileno()) and os.isatty(sys.stdout.fileno())):
        return True
    non_interactive = {"-p", "--print", "--prompt", "--version", "-v", "--help", "-h", "help", "usage", "update", "login", "logout", "acp", "mcp", "plugin", "plugins", "models", "agent", "agents", "conversations", "changelog", "install", "mic-serve"}
    for arg in cmd[1:]:
        if arg in non_interactive or arg.startswith("--output-format") or arg.startswith("--input-format"):
            return True
    return False


def main():
    if len(sys.argv) < 2:
        sys.stderr.write("Usage: ag-pty-proxy <command> [args...]\n")
        sys.exit(2)

    cmd = sys.argv[1:]
    if should_passthrough_direct(cmd):
        os.execvp(cmd[0], cmd)

    stdin_fd = sys.stdin.fileno()
    stdout_fd = sys.stdout.fileno()
    old_tty = termios.tcgetattr(stdin_fd)
    winsize = get_winsize(stdin_fd)

    master_fd, slave_fd = pty.openpty()
    try:
        termios.tcsetattr(slave_fd, termios.TCSANOW, old_tty)
    except OSError:
        pass
    set_winsize(master_fd, winsize)

    pid = os.fork()
    if pid == 0:
        os.close(master_fd)
        os.setsid()
        try:
            fcntl.ioctl(slave_fd, termios.TIOCSCTTY, 0)
        except OSError:
            pass
        os.dup2(slave_fd, 0)
        os.dup2(slave_fd, 1)
        os.dup2(slave_fd, 2)
        if slave_fd > 2:
            os.close(slave_fd)
        os.execvp(cmd[0], cmd)
        os._exit(127)

    os.close(slave_fd)

    runtime_dir = os.environ.get("XDG_RUNTIME_DIR") or f"/tmp/agentpager-pty-{os.getuid()}"
    sock_dir = os.path.join(runtime_dir, "agentpager-pty")
    os.makedirs(sock_dir, mode=0o700, exist_ok=True)
    try:
        os.chmod(sock_dir, 0o700)
    except OSError:
        pass
    sock_path = os.path.join(sock_dir, f"{pid}.sock")
    try:
        os.unlink(sock_path)
    except FileNotFoundError:
        pass

    server = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    server.bind(sock_path)
    os.chmod(sock_path, 0o600)
    server.listen(8)
    server.setblocking(False)

    pending_writes = []

    def on_winch(signum, frame):
        set_winsize(master_fd, get_winsize(stdin_fd))

    def on_term(signum, frame):
        try:
            os.kill(pid, signum)
        except ProcessLookupError:
            pass

    signal.signal(signal.SIGWINCH, on_winch)
    signal.signal(signal.SIGTERM, on_term)
    signal.signal(signal.SIGHUP, on_term)

    sel = selectors.DefaultSelector()
    sel.register(stdin_fd, selectors.EVENT_READ, "stdin")
    sel.register(master_fd, selectors.EVENT_READ, "master")
    sel.register(server, selectors.EVENT_READ, "server")

    tty.setraw(stdin_fd)
    exit_code = 0
    try:
        running = True
        while running:
            now = time.monotonic()
            timeout = 0.2
            if pending_writes:
                due_in = min(t - now for t, _ in pending_writes)
                timeout = max(0.0, min(timeout, due_in))

            try:
                events = sel.select(timeout=timeout)
            except InterruptedError:
                continue

            now = time.monotonic()
            if pending_writes:
                still = []
                for due, payload in pending_writes:
                    if due <= now:
                        write_all(master_fd, payload)
                    else:
                        still.append((due, payload))
                pending_writes = still

            for key, _ in events:
                tag = key.data
                if tag == "stdin":
                    try:
                        data = os.read(stdin_fd, 4096)
                    except OSError:
                        data = b""
                    if not data:
                        sel.unregister(stdin_fd)
                        continue
                    write_all(master_fd, data)
                elif tag == "master":
                    try:
                        data = os.read(master_fd, 16384)
                    except OSError as e:
                        if e.errno == errno.EIO:
                            running = False
                            break
                        raise
                    if not data:
                        running = False
                        break
                    write_all(stdout_fd, data)
                elif tag == "server":
                    try:
                        conn, _ = server.accept()
                    except OSError:
                        continue
                    with conn:
                        conn.settimeout(1.0)
                        chunks = []
                        while True:
                            try:
                                chunk = conn.recv(4096)
                            except OSError:
                                break
                            if not chunk:
                                break
                            chunks.append(chunk)
                        raw = b"".join(chunks).decode("utf-8", errors="ignore").strip()
                        if not raw:
                            continue
                        try:
                            msg = json.loads(raw)
                            text = msg.get("text", "")
                            submit = msg.get("submit", True)
                            delay_ms = int(msg.get("enterDelayMs", 100))
                        except Exception:
                            text = raw
                            submit = True
                            delay_ms = 100
                        if text:
                            write_all(master_fd, text.encode("utf-8"))
                        if submit:
                            pending_writes.append((time.monotonic() + delay_ms / 1000.0, b"\r"))
                        try:
                            conn.sendall(b"OK\n")
                        except OSError:
                            pass

            wpid, status = os.waitpid(pid, os.WNOHANG)
            if wpid == pid:
                exit_code = os.waitstatus_to_exitcode(status)
                while True:
                    r, _, _ = select.select([master_fd], [], [], 0.02)
                    if not r:
                        break
                    try:
                        data = os.read(master_fd, 16384)
                        if not data:
                            break
                        write_all(stdout_fd, data)
                    except OSError:
                        break
                running = False
    finally:
        try:
            termios.tcsetattr(stdin_fd, termios.TCSAFLUSH, old_tty)
        except OSError:
            pass
        sel.close()
        server.close()
        try:
            os.close(master_fd)
        except OSError:
            pass
        try:
            os.unlink(sock_path)
        except OSError:
            pass

    sys.exit(exit_code)


if __name__ == "__main__":
    main()
