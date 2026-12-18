# Credits and scope

Outer Wilds MCP is an independent community project. It has no affiliation with or endorsement from Mobius Digital, Annapurna Interactive or Valve.

The [MIT license](LICENSE) covers the original connector code, tests and documentation. The game, its trademarks, artwork, audio and assemblies remain with their respective owners. This repository does not distribute the game, mod loader, encoder, game icon or player data. Use your own Steam installation.

## Acknowledgments

- [sreekarVyas/outer-wilds-mcp](https://github.com/sreekarVyas/outer-wilds-mcp) informed the distinction between live game state and saved progress.
- [Hawkbat/NeuroPilot](https://github.com/Hawkbat/NeuroPilot) was a reference for working with the ship's autopilot.

This project implements its own input and observation bridge. Neither reference project is required at runtime.

## Separately obtained components

[OWML](https://github.com/ow-mods/owml), its bundled libraries including Harmony, the [Python packages](requirements.txt), the FFmpeg executable provided by imageio-ffmpeg and the optional [OpenAI tunnel client](https://github.com/openai/tunnel-client) are subject to their respective licenses. The installer obtains dependencies locally. Review their terms before distributing any build or runtime files.
