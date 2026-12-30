# Zimra

A desktop rhythm game that helps you practise reading sheet music. Notes scroll across the staff and you play them in real time on a MIDI keyboard (or your computer keyboard) to defeat incoming waves of enemies.

![Gameplay](screenshots/gameplay.png)

## Features

- **MIDI keyboard input:** reads `Note On` / `Note Off` events and key velocity in real time using DryWetMIDI. A computer-keyboard fallback is included, but the game plays best with a MIDI keyboard.
- **Custom 2D game loop:** built on Raylib with frame-rate-independent updates, running at ~60 FPS.
- **Time-based hit detection:** scrolling notes are aligned with input timestamps so hits are judged by timing.
- **Level editor:** build levels interactively, place decorations and configure visual effects. Levels are stored as JSON.
- **MIDI parser:** converts raw MIDI data into gameplay events.
- **GLSL post-processing:** four shader effects, including chromatic aberration and pixelation.
- **Separated architecture:** input handling, game state and rendering are kept in separate files (`Gameplay.cs`, `LevelLoader.cs`, `LevelEditor.cs`, `Ui.cs`, `Models.cs`).

## Screenshots

| Menu | Level map |
|---|---|
| ![Menu](screenshots/menu.png) | ![Level map](screenshots/level_map.png) |

| Level editor | Results |
|---|---|
| ![Editor](screenshots/editor.png) | ![Results](screenshots/results.png) |

## Built with

- **Language:** C# (.NET)
- **Graphics and audio:** [Raylib-cs](https://github.com/ChrisDill/Raylib-cs)
- **MIDI:** [DryWetMIDI](https://github.com/melanchall/drywetmidi)

## Run it

This is a work-in-progress prototype.

**Prerequisites:** .NET SDK 8.0 or higher. A MIDI keyboard connected over USB is recommended but optional.

```bash
git clone https://github.com/nk54378/Zimra.git
cd Zimra
dotnet run
```

## Known issues

- Chord blocks keep responding to previously held keys.
- The treble and bass clefs are slightly too large.
- Stems on quavers, semiquavers etc. need fixing.
- Ledger line placement needs adjusting.

## Planned

- More backgrounds, a foreground/floor, and sprites for characters and enemies
- Key-signature highlighting on the staff
- Sound effects for buttons
- Particles, gradients and motion blur
- Tips before levels
