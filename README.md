# Stellar.MultiTool

A StellarResonance plugin with small quality-of-life tools, all in one hub window:

- **Mute Instruments**: silence other players' instruments (Blacklist or Whitelist). Their animation and nameplate stay as they are.
- **Auto-Accept Invites**: accept party and social invites from the players you list, and optionally every party join request. Players can be added by UID or with the **Auto-Accept** button on their name card.
- **Language & Text**: show every text and voice language this game client ships in the game's Settings › Language, and optionally turn off the letter-by-letter animation so NPC conversation text appears instantly.
- **Effect Filter**: hide the skill effects other players cast, in dungeons and raids or everywhere, for smoother busy fights. You can also choose to hide your own effects, boss and monster effects, or telegraphs; by default they all stay.
- **Power Saving**: turn on the game's screensaver while you're away. It lowers the frame rate and covers the screen until you press its Exit button or your hotkey (End by default, changeable in Settings › Hotkeys).
- **Dungeon**: get through dungeons faster. Show the result screen's Leave button right away or leave automatically after a delay you choose, skip the full-screen start countdown (a small HUD countdown shows instead), and skip boss and story cutscenes (with an optional HUD countdown of how long others still watch them).

![The MultiTool hub](docs/hub.png)

![The Dungeon tool](docs/dungeon.png)

## Build

The plugin builds against the published SDK from NuGet.org, so you don't need a framework checkout or a game install:

```bash
dotnet build -c Release
```

Requires Stellar framework 2.33.0 or newer. For a local deploy, copy `Local.props.example` to `Local.props` and set `GameInstallDir`.

## Release

Published through the [plugin registry](https://github.com/StellarProtocol/StellarResonancePlugins). The manifest pins this repo and a commit, and CI builds it in an isolated container.

## Credits

- Dungeon tool (skip cutscenes, start countdown skip, leave options) — contributed by EGYN

## License

AGPL-3.0-or-later.
