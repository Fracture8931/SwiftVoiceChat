## ⚠ Requirement: port forwarding

**The server host must forward UDP port 2470** (or the port set in `[Relay] Port` in the config) to the machine running the Valheim server. SwiftVoiceChat's voice relay runs inside the server process on that port. **Without the forward, voice chat only works on your local network (LAN)** — players connecting over the internet will not be able to reach the voice relay.

# SwiftVoiceChat

**Proximity voice chat for Valheim, built for low latency.**

Talk to the players around you — voices are positional, fade with distance, and are occluded by walls. No external programs, no accounts: one plugin on the client and the server, and you're talking.

### Why SwiftVoiceChat

- **Low latency first.** A lightweight UDP relay built into the server process and 20 ms voice frames keep the delay between speaking and being heard as small as possible. What you say lands while it still matters.
- **Speaker display.** An on-screen list shows who you are hearing right now, with their distance — no more guessing who just talked. The bar under each name is a live voice gauge: it moves with the speaker's voice, and distance caps how high it can go, so a distant speaker's gauge peaks lower than a close one's. Both the speaker list and the speaking icon shown above a talking player's head can be dragged to wherever you want them: open the settings panel (F8) and drag the previews — the positions are saved.
- **Server-wide announce.** One key talks to everyone on the server, across any distance — for warnings, gatherings, and boss calls.
- **Per-player volume.** Everyone's mic is different — set each player's volume individually. Turn up the quiet one, turn down the loud one, without touching anyone else.
- **Real noise cancellation.** RNNoise-based suppression strips out fans, keyboard clatter, and room noise before your voice ever leaves your PC — and an adjustable noise gate cuts the mic cleanly between phrases, so silence is actually silent.
- **Mono receive mode.** Playing with one ear free? Mix all voices down to mono, so a voice panned to your deaf side is never lost.
- **Your audio devices, your choice.** Both the recording (microphone) and playback devices can be selected independently in the in-game panel — headsets, USB mics, virtual audio cables, multi-device setups all work the way you wired them.

### Features

- 3D positional proximity voice: distance attenuation, stereo panning, wall occlusion
- RNNoise-based noise suppression plus an adjustable noise gate
- Push-to-talk, toggle, and announce modes (all keys rebindable)
- Per-player volume and mute, plus a mono receive mode
- Independent microphone and playback device selection
- Draggable speaker list and overhead speaking icon (position them from the F8 panel)
- In-game settings panel — no config-file editing needed for the basics
- Configurable relay port (default UDP 2470) for server admins
- The same single DLL works as client and server plugin

### Installation

1. Install BepInEx.
2. Put `SwiftVoiceChat.dll` in `BepInEx/plugins` — on every client **and** on the server.
3. Make sure the relay port (UDP 2470 by default) can reach the server, and that the port setting matches on the server and all clients.

No passwords to configure or share: on first start the server generates its own relay secret and hands it only to players who actually join the game, over the game connection itself.

Join a world and talk. That's it.

## Bug reports & feature requests

Open an [Issue](https://github.com/Fracture8931/SwiftVoiceChat/issues) in this repository. Thunderstore has no comment section, so reports posted there cannot be read.
