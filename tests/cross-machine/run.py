"""Drives two real SideRow windows through the room scenarios, on this PC or on this PC and a Mac.

    python tests/cross-machine/run.py                      both windows on this PC
    python tests/cross-machine/run.py --host win --guest mac
    python tests/cross-machine/run.py --host mac --guest win
    python tests/cross-machine/run.py --only drops kick    some of the scenarios

README.md in this folder explains the builds it needs.
"""

import argparse
import hashlib
import json
import os
import queue
import shutil
import subprocess
import sys
import threading
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path, PurePosixPath

ROOT = Path(__file__).resolve().parents[2]
RUNS = ROOT / "artifacts" / "cross-machine"
MEDIA = RUNS / "media"
LOST = "Connection lost"
# Big Buck Bunny, on the channel of the Blender Foundation.
PAGE = "https://www.youtube.com/watch?v=aqz-KE-bpKQ"
SHOW = {
    # Both computers have these. The second set has the same length and frame rate but other bytes.
    "Show/Season 1/Show.S01E01.mp4": "clip.mp4",
    "Show/Season 1/Show.S01E02.mp4": "clip-tail.mp4",
    "Show/Season 2/Show.S02E01.mkv": "clip.mkv",
}


class Failure(Exception):
    pass


def make_media():
    """Two minutes each, and small: a Mac may be on a phone's data plan."""
    MEDIA.mkdir(parents=True, exist_ok=True)

    def ffmpeg(name, *arguments):
        if not (MEDIA / name).exists():
            subprocess.run(["ffmpeg", "-v", "error", "-nostdin", "-y", *arguments, str(MEDIA / f"new-{name}")], check=True)
            (MEDIA / f"new-{name}").rename(MEDIA / name)

    for name, rate in (("clip.mp4", "250k"), ("movie.mp4", "1100k")):
        ffmpeg(name, "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=30:duration=120",
               "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=120",
               "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-g", "30",
               "-b:v", rate, "-minrate", rate, "-maxrate", rate, "-bufsize", rate,
               "-x264-params", "nal-hrd=cbr", "-c:a", "aac", "-b:a", "64k", "-movflags", "+faststart")
    # The same length and frame rate, other bytes.
    for name in ("clip-tail.mp4", "clip.mkv"):
        ffmpeg(name, "-i", str(MEDIA / "clip.mp4"), "-map", "0", "-c", "copy")


class Windows:
    name = "win"

    def __init__(self, folder):
        folder.mkdir(parents=True, exist_ok=True)
        self.folder = folder
        self.app = ROOT / "artifacts" / "RemoteTest" / "SideRow.Desktop.exe"

    def path(self, *parts):
        return str(self.folder.joinpath(*parts))

    def place(self, source, *parts):
        target = self.folder.joinpath(*parts)
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(source, target)
        return str(target)

    def make_folder(self, *parts):
        self.folder.joinpath(*parts).mkdir(parents=True, exist_ok=True)
        return self.path(*parts)

    def sha256(self, path):
        return hashlib.sha256(Path(path).read_bytes()).hexdigest()

    def launch(self, data, hooks, errors):
        env = dict(os.environ, SIDEROW_TEST_DATA=self.path(data), SIDEROW_TEST_HOOKS=json.dumps(hooks))
        return subprocess.Popen([str(self.app)], env=env, cwd=self.folder, stdin=subprocess.PIPE,
                                stdout=subprocess.PIPE, stderr=errors, encoding="utf-8")

    def tools(self, data, keep=False):
        pass

    def processes(self, pid):
        """The names of the app's child processes, and its memory in MiB."""
        script = (f"(Get-CimInstance Win32_Process -Filter 'ParentProcessId={pid}').Name -join ',';"
                  f"[int]((Get-Process -Id {pid}).WorkingSet64/1MB)")
        lines = subprocess.run(["powershell", "-NoProfile", "-Command", script], capture_output=True,
                               text=True, check=True).stdout.split("\n")
        return [x for x in lines[0].strip().split(",") if x and x != "conhost.exe"], int(lines[1])


class Mac:
    """The same thing over SSH. `ssh mac` has to work without a password."""
    name = "mac"
    home = PurePosixPath("siderow-xm")

    def __init__(self, folder):
        self.absolute = PurePosixPath(self.run("pwd").strip()) / self.home
        self.folder = self.absolute / "runs" / folder.parent.name / folder.name
        self.app = self.absolute / "SideRow.app/Contents/MacOS/SideRow.Desktop"

    @staticmethod
    def run(command, **options):
        done = subprocess.run(["ssh", "mac", command], capture_output=True, encoding="utf-8", **options)
        if done.returncode:
            raise Failure(f"ssh mac {command}: {done.stderr}")
        return done.stdout

    def path(self, *parts):
        return str(self.folder.joinpath(*parts))

    def place(self, source, *parts):
        # Media is sent once and then cloned for each run.
        source, target = Path(source), self.path(*parts)
        cached = str(self.absolute / "media" / source.name)
        size = source.stat().st_size
        self.run(f"mkdir -p '{PurePosixPath(cached).parent}' '{PurePosixPath(target).parent}'")
        if self.run(f"stat -f %z '{cached}' 2>/dev/null || true").strip() != str(size):
            subprocess.run(["scp", "-q", str(source), f"mac:{cached}"], check=True)
        self.run(f"cp -c '{cached}' '{target}'")
        return target

    def make_folder(self, *parts):
        self.run(f"mkdir -p '{self.path(*parts)}'")
        return self.path(*parts)

    def sha256(self, path):
        return self.run(f"shasum -a 256 '{path}'").split()[0]

    def launch(self, data, hooks, errors):
        self.make_folder(data)
        command = (f"cd '{self.folder}' && SIDEROW_TEST_DATA='{self.path(data)}' "
                   f"SIDEROW_TEST_HOOKS='{json.dumps(hooks)}' exec '{self.app}'")
        return subprocess.Popen(["ssh", "mac", command], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                stderr=errors, encoding="utf-8")

    def tools(self, data, keep=False):
        """yt-dlp and QuickJS are downloaded once and then cloned for each run."""
        source, target = self.absolute / "tools", self.path(data, "tools")
        if keep:
            source, target = target, source
        self.run(f"[ ! -d '{source}' ] || [ -e '{target}' ] || cp -Rc '{source}' '{target}'")

    def processes(self, pid):
        children = self.run(f"pgrep -P {pid} -l || true").split("\n")
        return [x.split(None, 1)[1] for x in children if x], int(self.run(f"ps -o rss= -p {pid}")) // 1024


class App:
    """One window. Commands are answered in order with the window's state."""

    def __init__(self, machine, role, log, folder, hooks):
        self.machine, self.role, self.log = machine, role, log
        self.errors = folder / f"{role}.stderr.txt"
        with open(self.errors, "wb") as errors:
            self.process = machine.launch(f"data-{role}", hooks, errors)
        self.lines = queue.Queue()
        threading.Thread(target=self.read, daemon=True).start()
        self.state = {}
        self("name", name=role.capitalize(), wait=40)

    def read(self):
        for line in self.process.stdout:
            self.lines.put(line)
        self.lines.put(None)

    def __call__(self, action, wait=15, **values):
        self.process.stdin.write(json.dumps({"do": action, **values}) + "\n")
        self.process.stdin.flush()
        try:
            line = self.lines.get(timeout=wait)
        except queue.Empty:
            raise Failure(f"{self.role} did not answer {action}") from None
        if line is None:
            raise Failure(f"{self.role} closed during {action}")
        self.state = json.loads(line)
        if action != "state":
            self.log(f"{self.role}: {action} {values}")
        if "error" in self.state:
            raise Failure(f"{self.role} {action}: {self.state['error']}")
        return self.state

    def until(self, what, check, wait=20.0):
        end = time.monotonic() + wait
        while not check(self("state")):
            if time.monotonic() > end:
                raise Failure(f"{self.role}: {what}\n{json.dumps(self.state, indent=1)}")
            time.sleep(0.05)
        self.log(f"{self.role}: {what} · {self.state['time']} ms")
        return self.state

    def peer_address(self, which=-1):
        """Where the other computer's packets last came from. Empty while only a relay is open."""
        lines = [x for x in self.errors.read_text("utf-8", "replace").splitlines() if x.startswith("path ")]
        return lines[which][5:] if lines else ""

    def close(self):
        try:
            self("quit", wait=5)
            return self.process.wait(10)
        except (Failure, OSError, subprocess.TimeoutExpired):
            self.process.kill()
            return "none, it had to be killed"


class Pair:
    def __init__(self, options, name, guest_hooks=None):
        self.folder = RUNS / f"{options.run}-{name}"
        self.folder.mkdir(parents=True)
        self.file = open(self.folder / "log.txt", "w", encoding="utf-8")
        self.start = time.monotonic()
        machines = {"win": Windows, "mac": Mac}
        # A folder each, or two windows on one computer would share their files.
        self.on_host, self.on_guest = machines[options.host](self.folder / "host"), machines[options.guest](self.folder / "guest")
        self.apps, self.public = [], options.public
        self.hooks = {"host": {}, "guest": dict(guest_hooks or {})}
        for role, name in (("host", options.host), ("guest", options.guest)):
            if name in options.interface:
                self.hooks[role]["interface"] = options.interface[name]

    def log(self, text):
        self.file.write(f"{time.monotonic() - self.start:7.2f}  {text}\n")
        self.file.flush()

    def __enter__(self):
        for machine, role in ((self.on_host, "host"), (self.on_guest, "guest")):
            self.apps.append(App(machine, role, self.log, self.folder, self.hooks[role]))
        self.host, self.guest = self.apps
        return self

    def __exit__(self, kind, error, _):
        if error:
            self.log(f"FAILED {error}")
        codes = {app.role: app.close() for app in self.apps}
        self.file.close()
        require(error or not any(codes.values()), f"did not close cleanly, exit codes {codes}")

    def join(self, by_code=False):
        """Joins with the code when the DHT is part of the test, otherwise with the SR1- invite."""
        local = not (self.public or by_code)
        self.host("host", local=local)
        self.host.until("room created", lambda s: s["invite"])
        code = self.host.state["invite"]
        if by_code:
            self.host.until("code published", lambda s: s["code"] and s["dht"] == "published", 60)
            code = self.host.state["code"]
        self.guest("join", code=code, local=local)
        self.guest.until("joined", lambda s: s["epoch"], 60)

    def press_play(self):
        """The host ignores the key until it has heard that every guest is ready."""
        self.host.until("everyone ready", lambda s: s["everyoneReady"], 10)
        self.host("toggle")

    def open_both(self, name, source="clip.mp4", guest_source=None):
        self.host("open", path=self.on_host.place(MEDIA / source, name))
        self.guest("open", path=self.on_guest.place(MEDIA / (guest_source or source), name))
        self.both("matched", lambda s: s["ready"] and s["revision"] > 0 and s["paused"])

    def both(self, what, check, wait=20.0):
        for app in self.apps:
            app.until(what, check, wait)

    def play(self):
        # The key does nothing until this side has heard that everyone is ready.
        self.guest.until("everyone ready", lambda s: s["everyoneReady"], 10)
        self.guest("toggle")
        self.both("playing", lambda s: s["playing"] and s["time"] > 1200)
        # A new timeline takes a moment to settle.
        time.sleep(1.5)

    def reset(self):
        for app in self.apps:
            app("reset")

    def in_sync(self, limit=600):
        self.guest.until(f"within {limit} ms of the host",
                         lambda s: s["drift"] is not None and abs(s["drift"]) < limit)


def require(condition, message, *states):
    if not condition:
        raise Failure(message + "".join("\n" + json.dumps(s, indent=1) for s in states))


def discovery(options):
    """Join by 12-character code over the public DHT, one process, and an honest connection label."""
    with Pair(options, "discovery") as room:
        room.join(by_code=True)
        code = room.host.state["code"]
        require(len(code.replace("-", "")) == 12, f"unexpected code {code}")
        room.guest.until("direct", lambda s: s["route"] == "Direct" and s["pill"].startswith("Direct"), 30)
        room.host.until("direct", lambda s: s["route"] == "Direct", 30)
        room.open_both("Movie.mp4")
        facts = [f"direct to {room.guest.peer_address()}"]
        for app in room.apps:
            children, memory = app.machine.processes(app.state["pid"])
            require(not children, f"{app.role} started {children}")
            facts.append(f"{app.role} {memory} MiB, no child processes")
        room.guest("language", code="de")
        room.guest.until("translated label", lambda s: s["pill"].startswith("Direkt"))
        return ", ".join(facts)


def upgrade(options):
    """The guest may only dial the relay, so a direct path has to be found while connected."""
    with Pair(options, "upgrade", {"hideAddresses": True}) as room:
        room.public = True
        room.join()
        room.guest.until("direct", lambda s: s["route"] == "Direct" and s["pill"].startswith("Direct"), 45)
        room.host.until("direct", lambda s: s["route"] == "Direct", 10)
        routes, pills = room.guest.state["routes"], room.guest.state["pills"]
        # On a fast network the direct path can open before the room lets the guest in. The log of the engine shows it.
        early = routes == ["Direct"] and room.guest.peer_address(0) != ""
        require(early or routes[:1] == ["Relay"], f"the relay came first, but the app saw {routes}")
        require((early or "Relay" in pills) and pills[-1] == "Direct", f"connection button showed {pills}")
        # The relay stays open as a spare. The label must not go back to it.
        time.sleep(5)
        after = room.guest("state")["routes"]
        require(after == routes, f"the label changed again: {after}")
        return ("Direct before the room opened" if early else " → ".join(routes)) + f", direct to {room.guest.peer_address()}"


def drops(options):
    """Short interruptions go unnoticed, long ones pause both sides and say why."""
    with Pair(options, "drops") as room:
        room.join()
        room.open_both("Movie.mp4")
        room.play()
        notes = []
        for kind, side, ms in (("silent", 1, 3500), ("cut", 1, 2500), ("cut", 0, 2500)):
            room.reset()
            revision, epoch = room.host.state["revision"], room.host.state["epoch"]
            room.apps[side]("outage", kind=kind, ms=ms)
            room.guest.until("quiet reconnecting label", lambda s: s["reconnecting"] and s["pill"] == "Reconnecting…", 5)
            room.both("back", lambda s: s["epoch"] and not s["reconnecting"], 8)
            time.sleep(1.5)
            for app in room.apps:
                state = app("state")
                require(state["running"] and state["playing"], f"{kind} {ms} ms stopped the {app.role}", state)
                require(not any(LOST in a for a in state["actions"]), f"{kind} {ms} ms showed a warning", state)
                require(state["longestStop"] < 400, f"{kind} {ms} ms: playback stood still", state)
            require(room.host.state["revision"] == revision, "the reconnect moved the shared timeline", room.host.state)
            require((room.host.state["epoch"] != epoch) == (kind == "cut"), "unexpected session", room.host.state)
            room.in_sync()
            notes.append(f"{kind} {ms} ms: {max(a.state['longestStop'] for a in room.apps)} ms still")

        room.reset()
        started = time.monotonic()
        room.guest("outage", kind="cut", ms=8000)
        room.guest.until("paused with a warning", lambda s: not s["playing"] and any(LOST in a for a in s["actions"]), 7)
        waited = time.monotonic() - started
        require(3.9 < waited < 6.5, f"the warning came after {waited:.1f} s", room.guest.state)
        room.host.until("paused with a warning", lambda s: not s["playing"] and any(LOST in a for a in s["actions"]), 3)
        room.both("reconnected", lambda s: s["epoch"] and s["ready"], 25)
        require(not room.host("state")["playing"], "the host started again by itself", room.host.state)
        room.press_play()
        room.both("playing again", lambda s: s["playing"], 10)
        room.in_sync()
        notes.append(f"cut 8000 ms: paused after {waited:.1f} s")
        return ", ".join(notes)


def pause_in_gap(options):
    """What the host does while a guest is away still reaches the guest."""
    with Pair(options, "gap") as room:
        room.join()
        room.open_both("Movie.mp4")
        room.play()
        room.guest("outage", kind="cut", ms=2500)
        room.host.until("guest away", lambda s: s["reconnecting"], 5)
        room.host("toggle")
        room.host.until("host paused", lambda s: not s["playing"])
        room.guest.until("guest paused on return", lambda s: s["epoch"] and not s["playing"], 10)
        require(abs(room.guest.state["time"] - room.host("state")["time"]) < 400, "positions differ",
                room.host.state, room.guest.state)
        return "paused at the same place"


def resume(options):
    """The host is asked about a saved position, and everyone follows the answer."""
    with Pair(options, "resume") as room:
        room.join()
        name, saved = "Movie.mp4", 41000
        path = room.on_host.place(MEDIA / "clip.mp4", name)
        room.host("history", path=path, position=saved, duration=120000)
        # The guest's own saved position must not matter.
        guest_path = room.on_guest.place(MEDIA / "clip.mp4", name)
        room.guest("history", path=guest_path, position=12000, duration=120000)
        room.host("open", path=path)
        room.host.until("asked", lambda s: s["offer"] and s["paused"])
        require(room.host.state["offerText"] == "Resume from 00:41 for everyone", room.host.state["offerText"])
        room.guest("open", path=guest_path)
        room.both("matched", lambda s: s["ready"] and s["revision"] > 0 and s["paused"])
        require(not room.guest("state")["offer"], "the guest was asked too", room.guest.state)
        require(room.guest.state["time"] < 500, "the guest used its own position", room.guest.state)
        room.host("resume")
        room.both("at the saved position", lambda s: abs(s["time"] - saved) < 400 and not s["offer"])
        room.guest.until("everyone ready", lambda s: s["everyoneReady"], 10)
        room.guest("toggle")
        room.both("playing from there", lambda s: s["playing"] and s["time"] > saved + 800)
        room.in_sync()

        # The other answer.
        room.host("toggle")
        room.host("history", path=path, position=saved, duration=120000)
        room.host("open", path=path)
        room.host.until("asked again", lambda s: s["offer"] and s["paused"] and s["ready"])
        room.host("restart")
        room.both("at the start", lambda s: s["time"] < 400 and s["ready"] and not s["offer"])

        # Chosen before anyone else has the video open. Opening a file saves the position of the last
        # one, hence another file.
        path = room.on_host.place(MEDIA / "clip.mp4", "Other.mp4")
        guest_path = room.on_guest.place(MEDIA / "clip.mp4", "Other.mp4")
        room.guest("leave")
        room.host("leave")
        room.join()
        room.host("history", path=path, position=saved, duration=120000)
        room.host("open", path=path)
        room.host.until("asked without guests ready", lambda s: s["offer"] and s["paused"])
        room.host("resume")
        room.host.until("moved alone", lambda s: abs(s["time"] - saved) < 400)
        room.guest("open", path=guest_path)
        room.both("guest follows", lambda s: s["ready"] and abs(s["time"] - saved) < 400)
        return "resumed at 00:41 on both, started over on both"


def episodes(options):
    """A guest who opened one file gets the next episode from the folders around it."""
    with Pair(options, "episodes") as room:
        room.join()
        for part, source in SHOW.items():
            room.on_host.place(MEDIA / source, part)
            # Episode 2 is another encode with its own name here, so only show and number match.
            other = {"Show/Season 1/Show.S01E02.mp4": ("Show/Season 1/Show.S01E02.1080p.mkv", "clip.mkv")}
            name, source = other.get(part, (part, source))
            room.on_guest.place(MEDIA / source, name)
        first, second, third = SHOW
        for app in room.apps:
            app("open", path=app.machine.path(*first.split("/")))
        room.both("episode 1", lambda s: s["ready"] and s["match"] == "Exact Match")
        room.host("open", path=room.on_host.path(*second.split("/")))
        room.guest.until("episode 2 opened by itself", lambda s: "S01E02.1080p" in s["movie"] and s["ready"], 15)
        require(room.guest.state["match"] == "Compatible", "unexpected match", room.guest.state)
        room.host("open", path=room.on_host.path(*third.split("/")))
        room.guest.until("next season opened by itself",
                         lambda s: "S02E01" in s["movie"] and s["ready"] and s["match"] == "Exact Match", 15)
        room.press_play()
        room.both("playing", lambda s: s["playing"] and s["time"] > 1000)
        return "same folder by name, next season's folder by content"


def allow_relay(room, percent):
    """Files start without a relay. Between two networks both people may have to allow one, which can
    still turn into a direct path. Returns how often they were asked: 0 or 1."""
    room.guest.until("sending or asking", lambda s: s["percent"] > percent or s["canRelay"] or s["transfer"] == "received", 30)
    if not room.guest.state["canRelay"]:
        return 0
    for app in room.apps:
        app.until("asked about the relay", lambda s: s["canRelay"], 10)
        app("relay")
    return 1


def transfer(options):
    """Send a movie, watch from 25 %, cut the connection on the way, compare the result."""
    with Pair(options, "transfer") as room:
        room.join()
        source = MEDIA / "movie.mp4"
        room.host("cap", mbps=8)
        room.host("open", path=room.on_host.place(source, "Movie.mp4"))
        room.host.until("open", lambda s: s["duration"] > 0 and s["paused"])
        room.host("offer")
        room.guest.until("offered", lambda s: s["transfer"] == "incoming")
        room.guest("save", folder=room.on_guest.make_folder("downloads"), early=True)
        asked = allow_relay(room, 0)
        room.guest.until("early start", lambda s: s["early"] and s["ready"], 120)
        percent = room.guest.state["percent"]
        require(25 <= percent < 100, f"started at {percent:.0f} %")
        room.both("ready", lambda s: s["ready"] and s["revision"] > 0)
        room.press_play()
        room.guest.until("watching the partial file", lambda s: s["playing"] and s["time"] > 800)
        room.host("outage", kind="cut", ms=2000)
        room.guest.until("reconnecting", lambda s: s["reconnecting"], 5)
        room.guest.until("back", lambda s: s["epoch"] and not s["reconnecting"], 10)
        room.host("cap", mbps=0)
        # A lost connection takes the permission back, so people are asked again.
        asked += allow_relay(room, room.guest.state["percent"])
        room.guest.until("received", lambda s: s["transfer"] == "received", 180)
        room.host.until("sent", lambda s: s["transfer"] == "sent", 15)
        saved = room.guest.state["files"][0]
        require(room.on_guest.sha256(saved) == hashlib.sha256(source.read_bytes()).hexdigest(), "the files differ")
        return f"watching from {percent:.0f} %, SHA-256 equal after a cut, relay allowed {asked} times"


def kick(options):
    """A changed code does not lock out a guest, and removing one works while it is away."""
    with Pair(options, "kick") as room:
        room.join(by_code=True)
        room.open_both("Movie.mp4")
        code, epoch = room.host.state["code"], room.host.state["epoch"]
        room.host("rotate")
        room.host.until("new code", lambda s: s["code"] and s["code"] != code, 60)
        room.guest("outage", kind="cut", ms=2000)
        room.both("back after the code changed", lambda s: s["epoch"] and s["epoch"] != epoch, 20)

        room.guest("outage", kind="cut", ms=3500)
        room.host.until("guest away", lambda s: s["reconnecting"], 5)
        require(room.host.state["members"] == 2, "the guest left the list, so it cannot be removed", room.host.state)
        room.host("kick")
        require(room.host("state")["guests"] == 0, "still in the room", room.host.state)
        room.guest.until("told about it", lambda s: not s["peer"] and "removed you" in s["help"], 20)
        require(not room.host("state")["epoch"], "the guest got back in", room.host.state)
        return "came back after a code change, stayed out after a kick"


def names(options):
    """A name changed in a room reaches the other person, and nothing else moves."""
    with Pair(options, "names") as room:
        room.join()
        room.both("both names", lambda s: sorted(s["names"]) == ["Guest", "Host"])
        room.open_both("Movie.mp4")
        require(not room.host("state")["transferOpen"], "Transfer is open although both have the file", room.host.state)
        room.play()
        revision, epoch = room.host.state["revision"], room.host.state["epoch"]
        for app, other, name in ((room.host, room.guest, "Zoë 映画"), (room.guest, room.host, "أحمد")):
            app("rename", name=name)
            for side in (app, other):
                side.until(f"{app.role} is now {name}", lambda s, name=name: name in s["names"], 10)
        room.both("still playing", lambda s: s["playing"] and s["revision"] == revision and s["epoch"] == epoch)
        room.guest("outage", kind="cut", ms=2000)
        room.guest.until("away", lambda s: s["reconnecting"], 5)
        room.both("names after a reconnect", lambda s: s["epoch"] and not s["reconnecting"] and sorted(s["names"]) == ["Zoë 映画", "أحمد"], 10)
        return "both names changed while playing and stayed after a reconnect"


def link(options):
    """Both computers open the same public page. Downloads yt-dlp and QuickJS through the app if they are missing."""
    with Pair(options, "link") as room:
        room.join()
        for app in room.apps:
            app("quality", height=options.quality)
        for app in room.apps:
            app.machine.tools(f"data-{app.role}")
            app("urldialog", url=PAGE)
            # The window looks for a runtime after it has opened.
            time.sleep(2)
            for button in ("DownloadYtDlpButton", "DownloadRuntimeButton"):
                if button in app("state")["dialogButtons"]:
                    app("clickdialog", button=button)
                    app.until(f"{button} is done", lambda s: s["dialogButtons"] and button not in s["dialogButtons"]
                              and "CancelDownloadButton" not in s["dialogButtons"], 180)
            app("clickdialog", button="CancelButton")
            app.machine.tools(f"data-{app.role}", keep=True)
        started = time.monotonic()
        room.host("url", url=PAGE)
        room.both("page opened", lambda s: s["link"] and s["ready"], 60)
        opened = time.monotonic() - started
        require(room.host.state["link"] == room.guest.state["link"], "different addresses", room.host.state, room.guest.state)
        room.press_play()
        room.both("playing", lambda s: s["playing"] and s["time"] > 1500, 30)

        def everyone_at(position, wait=25):
            began = time.monotonic()
            while True:
                states = [app("state") for app in room.apps]
                if all(s["playing"] and not s["holding"] and 500 < s["time"] - position < 25000 for s in states):
                    break
                require(time.monotonic() - began < wait, f"stuck after a jump to {position}", *states)
                time.sleep(0.2)
            room.in_sync()
            return time.monotonic() - began

        jumps = [f"{(room.host('seek', position=200000) and everyone_at(200000)):.1f} s",
                 f"{(room.guest('seek', position=90000) and everyone_at(90000)):.1f} s"]
        room.guest("toggle")
        room.both("paused", lambda s: s["paused"], 5)
        require(abs(room.host("state")["time"] - room.guest("state")["time"]) < 400, "paused at different places", room.host.state, room.guest.state)
        room.host("toggle")
        room.both("playing again", lambda s: s["playing"] and not s["holding"], 20)
        room.reset()
        room.guest("outage", kind="cut", ms=2500)
        room.guest.until("away", lambda s: s["reconnecting"], 5)
        room.both("back", lambda s: s["epoch"] and not s["reconnecting"] and s["playing"], 12)
        room.in_sync()
        return f"opened in {opened:.1f} s, {room.host.state['linkHeight']}p and {room.guest.state['linkHeight']}p, jumps {' and '.join(jumps)}"


def switching(options):
    """Another video opens while the last one is still starting, over and over, on each computer by itself."""
    with Pair(options, "switching") as pair:
        for app, machine in zip(pair.apps, (pair.on_host, pair.on_guest)):
            films = [machine.place(MEDIA / "clip.mp4", name) for name in ("One.mp4", "Two.mp4")]
            app("switch", path=films[0], other=films[1], **{"from": 0, "to": 300, "step": 20}, wait=60)
            app("library")
            app("open", path=films[0])
            app.until("open and paused", lambda s: s["duration"] > 0 and s["paused"])
            app("toggle")
            app.until("playing", lambda s: s["playing"] and s["time"] > 500)
        return "32 quick changes on both"


SCENARIOS = {f.__name__: f for f in (discovery, upgrade, drops, pause_in_gap, resume, episodes, transfer, kick, names, link, switching)}


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--host", choices=["win", "mac"], default="win")
    parser.add_argument("--guest", choices=["win", "mac"], default="win")
    parser.add_argument("--only", nargs="+", choices=SCENARIOS, default=list(SCENARIOS))
    parser.add_argument("--at-once", type=int, default=2, help="scenarios to run side by side")
    parser.add_argument("--quality", type=int, default=360, help="highest quality for the link scenario, 1080 is what the app starts with")
    parser.add_argument("--interface", nargs="+", default=[], metavar="win=ADDRESS",
                        help="network interface for each computer, to keep a VPN they share out of the test")
    options = parser.parse_args()
    options.interface = dict(x.split("=", 1) for x in options.interface)
    make_media()
    options.run = time.strftime("%Y%m%d-%H%M%S")
    # Local-only rooms listen on this computer alone.
    options.public = options.host != options.guest

    def attempt(name):
        started = time.monotonic()
        try:
            return name, True, SCENARIOS[name](options), time.monotonic() - started
        except (Failure, OSError, subprocess.SubprocessError, KeyError, ValueError) as error:
            return name, False, str(error), time.monotonic() - started

    failed = 0
    print(f"{options.host} hosts, {options.guest} joins. Logs: {RUNS / options.run}-*")
    with ThreadPoolExecutor(options.at_once) as pool:
        for name, passed, text, seconds in pool.map(attempt, options.only):
            failed += not passed
            print(f"{'PASS' if passed else 'FAIL'}  {name}  {seconds:.0f} s  {text.splitlines()[0]}", flush=True)
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
