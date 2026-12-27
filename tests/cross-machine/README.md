# Two real windows, on one or two computers

`run.py` starts SideRow twice, controls both windows and checks what they show. Each window reports its real player position, its room state and the messages on screen.

| Scenario | What it checks |
| --- | --- |
| `discovery` | A guest finds the room by its 12-character code over the public DHT |
| `upgrade` | A connection that starts on a relay turns direct, and the badge follows |
| `drops` | Drops under 5 seconds don't stop playback, a longer one pauses with a warning |
| `pause_in_gap` | A pause while the guest is away reaches the guest when it returns |
| `resume` | The host's saved position, for both answers |
| `episodes` | A guest who opened one file gets the next episode and the next season |
| `transfer` | A transfer with Early Start, cut on the way, then compared by SHA-256 |
| `kick` | A changed code doesn't lock out a guest, and a guest removed while away stays out |
| `names` | A name changed in the room reaches the other person and stays after a reconnect |
| `link` | Both computers open the same YouTube page and stay in step. Downloads yt-dlp and QuickJS through the app if they are missing |
| `switching` | Another video opens while the last one is still starting, while the window is busy |

## On one Windows PC

Build the controllable app and run. The first run also creates a few short videos with FFmpeg.

```powershell
./tests/cross-machine/Build-Windows.ps1
python tests/cross-machine/run.py
```

`--only drops kick` runs some of them. Windows open and close while it runs, and sound is muted.

## With a Mac

You need an Apple silicon Mac that `ssh mac` reaches without a password, with someone logged in on its desktop. Put `mac` in your SSH config. Copy the source to `~/siderow-xm/src` on the Mac and build there:

```sh
cd ~/siderow-xm/src
./packaging/Build-Mac.sh
./tests/cross-machine/build-mac.sh
```

Then, on the Windows PC:

```powershell
python tests/cross-machine/run.py --host win --guest mac
python tests/cross-machine/run.py --host mac --guest win
```

If both computers are on the same VPN, such as Tailscale, SideRow finds a direct path through it. To test the real networks, name the interface each computer should use:

```powershell
python tests/cross-machine/run.py --host win --guest mac --interface win=192.168.0.20 mac=172.16.0.30
```

`discovery` and `upgrade` print the address the direct path goes to.

The app on each side is a build with `RemoteTest` and the `test-hooks` engine. Neither is part of a release. Drops are made inside the engine, so the tests never touch the network settings of either computer.

Logs are in `artifacts/cross-machine/`, one folder per scenario.
