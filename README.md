# Bortle plugin for N.I.N.A.

Sends every frame N.I.N.A. saves to [Bortle](https://bortle.eu) while you
image, and tells Bortle when the sequence has ended. Bortle then develops the
night.

Bortle is an astrophotography cockpit that covers planning, capture, quality
control, stacking and the finished image. It runs as a hosted service at
bortle.eu or as your own install. This plugin is the piece that sits on the
telescope PC.

The plugin **only delivers data**:
- It controls no equipment.
- It never starts or stops a sequence.
- It cannot fail or delay a sequence.

Hardware safety (parking, meridian flip, safety monitor) stays entirely with
N.I.N.A.

## What happens during a night

1. **The sequence starts.** The plugin asks Bortle for a session. Bortle links
   it to tonight's plan, which carries the develop level chosen while planning:
   step by step, guarded, or automatic.
2. **N.I.N.A. saves a frame.** The plugin writes one small entry to its queue
   and returns immediately. A background task then streams the FITS file to
   Bortle. The file on this PC is never changed or deleted.

   There is one queue per N.I.N.A. profile, server address and plugin key
   (`%LOCALAPPDATA%\NINA\Bortle\queues\`). What was queued for one account
   goes only to that account: after a switch of profile, server or key, the
   old backlog waits until its own settings are active again, and the
   settings page counts it. Frames saved before a profile had any key go to
   the first key that same profile gets.

   Each sequence gets an id when it starts; its start, frames and end carry
   it, and an image goes to the sequence its exposure began in (N.I.N.A.'s
   timestamp), however late it is written. Bortle files everything by that
   id, so a late end only ends its own sequence, and a night ends when the
   last of its sequences has ended. Needs a Bortle server from 2026-11 or
   later.

   *Upload to Bortle* off stops sending as well as queuing: a backlog stays on
   disk, also across restarts, until it is switched on again. Two N.I.N.A.
   instances never overwrite each other's entries, and only one of them sends
   a given queue at a time.
3. **Something fails.**
   - **Network or server down:** the queue waits and tries again after 10 s,
     then doubling up to 5 min. After three failures of the same frame it tries
     another one each time: if that arrives, the first frame was the trouble
     and steps aside; if not, everything keeps waiting. The queue survives
     N.I.N.A. and the PC restarting.
   - **One frame that cannot be sent** (its folder is unreachable, the file is
     locked): after three tries it steps aside and the others go on. It is
     tried again every few minutes. A frame older than 7 days is given up only
     after its folder stayed unreachable for about a day of one N.I.N.A. run.
     An upload that hits the 15 min limit steps aside at once; if the next one
     does too, it is the line: the queue pauses between tries, and starts and
     ends wait for the frames, at most 6 h. Further tries never take more than
     about a quarter of the time while new frames are waiting.
   - **Wrong key or quota full:** the plugin pauses and says so on its settings
     page.
   - **Frame the server refuses** (not a FITS file): it is skipped and logged.
4. **The sequence ends.** The end is written to the queue at once and goes
   out after every frame before it, except those that stepped aside: they follow
   later, and Bortle then develops the project again. Bortle waits a few minutes for images
   N.I.N.A. is still saving, then develops all nights of each target together.

### Livestream

The panel *Bortle Livestream* (imaging tab → the panel menu) has one button,
*Live gehen*. It asks Bortle to stream the night to YouTube. The stream is
made on the Bortle server from the frames this plugin uploads anyway: a
growing live stack of the current target, with the object, frame count and
total exposure, never the site. This PC sends no video, so the observatory's
uplink and N.I.N.A. are not loaded by it. The YouTube stream key is entered
once in the Bortle cockpit under *Profil → Livestream*, never in N.I.N.A.
The stream ends by itself ten minutes after the sequence. For now only the
operator of a Bortle instance can stream.

Snapshots are not sent. Neither are images saved as XISF or TIFF: Bortle stacks
FITS, and the plugin warns once.

### The "Finish Bortle session" instruction

It is found in the Advanced Sequencer under *Bortle*. Put it **last in the End
area, after parking**. It waits until the last frames have reached Bortle, at
most *n* minutes (default 30), and then reports the end. If the time runs out,
the end stays queued and follows the frames, so nothing is lost.

When Bortle plans the night, it adds this instruction itself, provided
N.I.N.A. lists this plugin as loaded. Without the instruction, the end of the
sequence triggers the same thing.

## Getting access

You need a Bortle to deliver to. Two ways:

- **Hosted, at bortle.eu (private beta):** request access on
  [bortle.eu](https://bortle.eu) ("Zugang beantragen"). Each request is
  answered by hand; once your account exists, continue with Setup below.
- **Your own install:** Bortle is open source (AGPL-3.0) and runs on your own
  machine; see [the Bortle repository](https://github.com/benhartwich/bortle).

## Setup

1. In Bortle: **Profil → NINA-Plugin → Schlüssel erzeugen**. The key is shown
   once.
2. Install the plugin. Either:
   - through N.I.N.A.'s plugin manager, once it is listed there, or
   - by unzipping the release zip into `%LOCALAPPDATA%\NINA\Plugins\3.0.0\Bortle\`
     and restarting N.I.N.A.
3. N.I.N.A. → Options → Plugins → Bortle: enter Bortle's address and the key,
   then press *Verbindung testen*.
   - Hosted: `https://bortle.eu`.
   - Own install: the cockpit address, e.g. `http://192.168.1.20:3100`.

## The API it speaks

Every call carries the plugin key as `Authorization: Bearer bnp_…`. A plugin
key can do nothing but these calls.

| Call | What it does |
|---|---|
| `GET /capture/hello` | Connection test: the key's owner, tonight's plan, the develop level. |
| `POST /capture/sessions` `{"sequence": …}` | Opens a session, or continues the one opened within the last hours. |
| `PUT /capture/sessions/<id>/frames/<file>.fits?target=<name>` | One frame, streamed as the body. Sending the same frame twice stores it once. |
| `POST /capture/sessions/<id>/end` | Closes the session, which starts the development. |
| `GET /capture/livestream` | Whether the account's livestream is on and what it shows. Never the stream key. |
| `POST /capture/livestream/start`, `…/stop` | Starts or ends the livestream the server sends. |

How the answers are handled:
- 401/403 and 413 (quota) pause the plugin.
- 404 on a session means "start a new session".
- Any other 4xx skips the frame.
- 5xx and network errors are retried.

## Building

| Path | What it is |
|---|---|
| `src/Bortle.Capture.Core/` | Queue on disk, HTTP client, upload loop. Plain .NET 8, tested on any OS. |
| `src/Bortle.NinaPlugin/` | The N.I.N.A. side: events, settings page, sequencer instruction. `net8.0-windows`; it also compiles on Linux. |
| `tests/Bortle.Capture.Core.Tests/` | xunit tests of the core against a scripted fake server. |

```sh
dotnet test tests/Bortle.Capture.Core.Tests --filter "Category!=E2E"
./package.sh            # -> dist/Bortle-<version>.zip
```

`LiveServerTests` runs a night of two frames against a real Bortle:

```sh
BORTLE_E2E_URL=… BORTLE_E2E_KEY=bnp_… dotnet test --filter Category=E2E
```

### Releasing

1. Raise `AssemblyVersion` in `src/Bortle.NinaPlugin/Properties/AssemblyInfo.cs`.
2. Add a line to `CHANGELOG.md`.
3. Push a tag with exactly that version, e.g. `0.1.0.0`.

The release workflow builds on Windows and creates the zip and the N.I.N.A.
manifest with the N.I.N.A. team's own `CreateManifest.ps1`. Both are attached to
a GitHub release. Submitting the manifest to
[nina.plugin.manifests](https://github.com/isbeorn/nina.plugin.manifests) is a
deliberate, manual pull request by the maintainer.

## AI-assisted development

This plugin was written with substantial help from an AI model (Anthropic's
Claude), working under the direction of the maintainer. The commits it
co-wrote carry a `Co-Authored-By: Claude` trailer.

The maintainer, Benjamin Hartwich, is accountable for the code:
- he reviews it,
- tests it against N.I.N.A. and Bortle before every release,
- and maintains it.

Problems and questions go to this repository's issues.

## License

[GNU Affero General Public License v3.0](LICENSE), the same license as Bortle.

N.I.N.A. is © Stefan Berg and contributors, MPL-2.0. This plugin is not part
of N.I.N.A. and is not endorsed by its authors.
