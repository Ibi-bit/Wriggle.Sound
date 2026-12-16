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

Modelled on [Presence Footsteps](https://github.com/Sollace/Presence-Footsteps): steps fire on distance covered, with walk and run takes, a scuff on stopping or turning back, a double hit on landing and a little random pitch and volume.

```csharp
// OnEnter
_floors = _sound.LoadFootsteps(Path.Combine(AppContext.BaseDirectory, "Content/audio/footsteps"));
_mine   = new Footsteps(_floors);
_theirs = new Footsteps(_floors);   // one per character

// Update (positions and movement in tiles)
_sound.UpdateOwnFootsteps(_mine, dt, player.Moved, "wood", airborne: player.InAir, sneaking: player.Sneaking);
_sound.UpdateFootsteps(_theirs, dt, npc.TilePosition, npc.Moved, "concrete");
```

Recordings for `concrete`, `grass`, `gravel`, `lino`, `marble`, `rug`, `squeakywood` and `wood` are included and copied to `Content/audio/footsteps/` in your build output. They are from Presence Footsteps, included with permission, under PolyForm Shield 1.0.0 (see [`footsteps/LICENSE.md`](footsteps/LICENSE.md)); keep that file with them if you redistribute them.

To add your own, a floor material is a folder of audio files, named by event:

```
Content/audio/footsteps/
  wood/   wood_walk1.ogg  wood_walk2.ogg  wood_run1.ogg  wood_wander1.ogg ...
  gravel/ gravel_walk1.ogg ...  gravel_land1.ogg ...
```

Only `_walk` is required. `_run`, `_wander` (scuff) and `_land` are optional.

## Requirements and limits

- .NET 8, Linux x64 (only the Linux `libbass.so` is bundled).
- [BASS](https://www.un4seen.com/) is free for non-commercial use. **A commercial game needs a BASS licence.**
- `ffmpeg` on PATH is optional, for formats BASS can't decode (m4a, opus, video).
- One `SoundWorld` at a time. Up to 512 simultaneous sounds. Emitters don't move once started.
- 2D, one wall material, no HRTF (front and back sound the same).

## Changing the DSP

- `GpuSoundGrid.OutputGain` is measured so both bands match in free field. Re-measure if injection, cell size, rate or the path gain law changes.
- `SoundClip.Untilt` cancels the bass boost a 2D solver has over a 3D room. Removing it makes everything boomy.
- Loop length must be a multiple of `Upsample`, or the two bands drift apart.
- A clip's loudness suggestion must be measured before saturation, or it cancels out.
- The soft clipper is for short peaks only. The envelope in front of it must target <= the clipper knee, or loud continuous sound distorts.
