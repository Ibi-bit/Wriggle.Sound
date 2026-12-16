# Wriggle.Sound

Optional sound propagation for 2D games: sounds travel through rooms, come round doorways, muffle through walls and pan in stereo. Low frequencies are a wave simulation (GPU, with a CPU fallback); highs are geometric paths.

## Use

In the Raylib scene template, build with `-p:UseWriggleSound=true`. Elsewhere, add this repository as a Git submodule and reference `Wriggle.Sound.csproj`.

```csharp
using System.Numerics;
using Wriggle.Sound;

// OnEnter
var walls = new bool[128, 72];            // [x, y], true = wall, one tile = 12.5 cm
_sound = new SoundWorld(walls, listener: new Vector2(64, 36));
_shot  = _sound.Load("Content/audio/shot.wav");   // load once, reuse
_radio = _sound.Load("Content/audio/radio.mp3");
_sound.PlayLoop(_radio, new Vector2(20, 20));

// Update
_sound.SetListener(player.TilePosition, player.FacingRadians);
_sound.Output.Paused = dt <= 0f;
if (fired) _sound.Play(_shot, gun.TilePosition);
if (doorOpened) _sound.SetWall(40, 12, false);

// OnExit
_sound.Dispose();
```

`Output` has `Volume`, `TimeScale`, `SoftClip` and the visualiser image (`TryGetImage`). `FolderWatcher` loads sounds from a folder as they appear.

## Footsteps

Footsteps are a separate module built on this one: `Wriggle.Footsteps`.

## Requirements and limits

- .NET 8 and Raylib-cs 7.0.1. Audio output and decoding go through raylib (zlib licence), so call `Raylib.InitAudioDevice()` before creating a `SoundWorld`. Tested on Linux x64; Windows and macOS are untested.
- wav, mp3 and ogg load as they are. `ffmpeg` on PATH is needed for anything else (flac, m4a, opus, video).
- One `SoundWorld` at a time. Up to 512 simultaneous sounds. Emitters don't move once started.
- 2D, one wall material, no HRTF (front and back sound the same).

## Changing the DSP

- `GpuSoundGrid.OutputGain` is measured so both bands match in free field. Re-measure if injection, cell size, rate or the path gain law changes.
- `SoundClip.Untilt` cancels the bass boost a 2D solver has over a 3D room. Removing it makes everything boomy.
- Loop length must be a multiple of `Upsample`, or the two bands drift apart.
- A clip's loudness suggestion must be measured before saturation, or it cancels out.
- The soft clipper is for short peaks only. The envelope in front of it must target <= the clipper knee, or loud continuous sound distorts.
