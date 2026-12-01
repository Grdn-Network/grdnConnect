# Versioning

GRDN Connect follows [Semantic Versioning 2.0.0](https://semver.org): `MAJOR.MINOR.PATCH`.

- While pre-1.0 (`0.y.z`), behaviour and the HTTP API may change between minor versions.
- Releases are tagged `vX.Y.Z`. The git tag is the source of truth: the release
  workflow stamps it into `Info.json` at build time.
- Older non-SemVer tags (`v0.91.x`) are kept as history; clean SemVer applies from
  `0.92.0` forward.

## Multiplayer packets

dv-multiplayer matches a packet to its class by the class name, so two builds that
share a name but not its fields mis-read each other. Packets are therefore
append-only:

- Never change an existing packet class's fields. New data goes in a new class.
- A peer that doesn't know a class drops it, so a newer feature just doesn't work for
  an older peer. Nothing logs that; ops run on the latest release.
- The config request and reply carry `Protocol` and `ModVersion`, which is how a host
  and client log a version mismatch. Those two classes must never change, or that
  check breaks.

Protocol history (`ConnectMpChannel.ProtocolVersion`):

- 3: the config reply no longer carries the bot URL or token (clients ask the host to
  call the bot). Adds the bot request relay packets. Classes end in `V3Packet`.
- 2: adds `Protocol` and `ModVersion` to both config packets, and `ChannelsJson` to the
  reply.
- 1: 0.93.0-beta.1 to beta.4. Bot URL and token only.
