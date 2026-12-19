# RIGS Player

A Unity package that streams and plays `.rigs` Gaussian splat archives in URP. It draws still scans, large spatial scans and animated clips, on a PC and in single-pass stereo on Quest 2. It contains the viewer only: no samples, no menus and no scan data.

## Install

You need Unity 6000.3 with URP 17.3. In **Window → Package Manager → +**, choose one of these:

- **Install package from tarball** and pick `com.sidequest.creator-sdk.rigs-player-0.1.17.tgz`.
- **Install package from disk** and pick `package.json` in this folder.
- **Install package from git URL** with `https://github.com/SideQuestVR/rigs-splat.git?path=/packages/RigsPlayer#main`. The repository is private, so Git on this PC needs access to it.

## Set up

1. Choose **RIGS → Create viewer**. This also adds the RIGS feature to your URP renderers.
2. In the inspector, press **Choose .rigs file...** or type an address under **Source**. The scan appears in the Scene view.
3. Press Play to see movies move and to use colliders.

Outside play mode, a spatial scan draws up to 200,000 splats with `Auto` quality, and the Scene view in front decides which detail loads. Turn off **Show In Edit Mode** to keep a viewer empty until you press Play. This setting does not affect builds.

**RIGS → Add to URP renderer** does the renderer step alone, for example after you add a quality level.

To make archives, use the [RIGS Converter](../RigsConverter/README.md). When both packages are installed, its window has a **Preview** button.

## Use it from code

```csharp
using RigsV6;
using UnityEngine;

public class ShowScan : MonoBehaviour
{
    void Start()
    {
        var player = gameObject.AddComponent<RigsPlayer>();
        player.Loaded += () => Debug.Log($"{player.FrameCount} frames, {player.Bounds.size} units");
        player.Failed += error => Debug.Log("Cannot open the scan: " + error.Message);
        player.DetailPriority = DetailPriority.Range;
        player.Load("https://example.com/scan.rigs");
    }
}
```

### Methods and events

| Member | What it does |
| --- | --- |
| `Load(string)` | Opens a file path or an HTTPS address. Plain HTTP works for this device only (`127.0.0.1`). |
| `Load(TextAsset)` | Opens an archive in the project, renamed from `.rigs` to `.bytes`. It stays in memory, so use files for large scans. |
| `Unload()` | Closes the clip and frees its memory. |
| `Play()`, `Pause()` | `Play` starts over when a clip without `Loop` has reached its end. |
| `Seek(int)` | Goes to a frame. The last picture stays until that frame has arrived. |
| `Loaded`, `Failed` | Raised on the main thread. After `Failed` the clip is closed, and you can call `Load` again. |

### Settings

| Property | Default | Applies |
| --- | --- | --- |
| `Speed`, `Loop` | 1, on | At once |
| `Quality` | `Auto` | At once. `Auto` follows the clip, the device, the frame rate and the [slider](#performance-or-quality). `Fixed` uses `VisibleBudget`. |
| `VisibleBudget` | 50,000 | At once, from 25,000 to 400,000. On mobile a curve movie reopens when you raise it above what was loaded. |
| `Importance` | 1 | At once, from 0.1 to 10. For scenes with several players, see below. |
| `DetailPriority` | `Balanced` | At once. `Range` refines further away, `Fov` towards the edges of the view. Spatial scans only. |
| `AdaptiveResolution` | On | At once. See below. |
| `LoadFineDetail` | On | Reopens surface clips and still scans. Desktop only. Spatial scans always stream full detail. |
| `CreateCollider` | On | Within a few frames. Adds the archive's collision mesh, if it has one. See below. |
| `DetailSlots` | 160 | Reopens surface clips. Fewer slots use less GPU memory. |

Read-only: `Collider`, `Ready`, `Playing`, `Frame`, `FrameCount`, `FramesPerSecond`, `Bounds`, `ResidentPages` and `NetworkBytes`.

`AdaptiveResolution` lowers the **render scale of your URP asset** on mobile while a clip is open, so it affects the whole view. For spatial scans it also turns foveated rendering up. The old values return when the clip closes. Turn it off if your app controls resolution itself. Desktop render scale is never changed.

## Performance or quality

```csharp
RigsScene.Quality = 0.5f;   // 0 = performance, 1 = quality (default)
```

One slider for all players with `Quality` on `Auto`. The frame rate of the display comes first: the player adds splats and resolution while frames are on time and takes them back when they are late. The slider limits how far it goes up. Lower it to save battery or to leave room for the rest of your app.

| Device | Splats of a spatial scan | Render scale |
| --- | --- | --- |
| Quest 2 and unknown headsets | 62,500 to 100,000 | 0.42 to 0.7 |
| Quest 3, Steam Frame | 62,500 to 150,000 | 0.42 to 1 |
| PC, PCVR | 62,500 to 400,000 | Not changed |

On a PC, turn on **Player Settings → Frame Timing Stats**. The player then knows whether the graphics card or the processor is slow. None of this has been measured on a headset yet.

## Several scans in one scene

Add one **RIGS Player** per scan. As soon as two are open they work together:

- **One budget.** All players together draw up to `RigsScene.Budget` splats: 62,500 on mobile and 400,000 on desktop, or the current limit of a spatial scan in the scene, unless you set it. Size on screen decides who gets how many. Raise `Importance` on an object that people should look at.
- **Less detail far away.** Still scans and movies that are small on screen need few splats, and an object under about two pixels is left out.
- **Correct overlap.** Splats of all scans are sorted together, so an object can stand behind a wall of a scanned world, or inside it.
- **Hidden objects cost nothing** when the scene has baked occlusion culling (**Window → Rendering → Occlusion Culling**) and the camera uses it. Spatial scans are never hidden this way.
- **Opening** goes two at a time, the largest and most important ones first.

```csharp
RigsScene.Budget = 50000;   // 0 returns to the platform default
statue.Importance = 3;
```

Limits: up to 64 scans in view at once. A large spatial scan and an animated surface have a smallest size they cannot go below, so the total can go over the budget for a moment. Every player loads its own copy of its file, also when two show the same one. Still scans use up to twice the memory they use alone.

The speed of this on Quest 2 has not been measured yet.

## Archives

The player reads the type from the archive, so there is nothing to choose.

| Profile | Content | Splats drawn |
| --- | --- | --- |
| `static-gs-1` | Still scan | Up to 200,000 on desktop, 50,000 on mobile |
| `spatial-gs-1` | Large scan with detail pages | 50,000 to 100,000 on Quest 2, up to 400,000 on desktop |
| `frame-gs-1` | Movie with one set of round splats per frame | Up to 50,000 |
| `anim-1` | Movie with curve-coded motion. Older files name it `mint-gs-1` and still play. | Up to 400,000 on desktop. 40,000 to 120,000 on mobile with `Auto`. |
| No profile | Animated surface | Up to 200,000 on desktop, 50,000 on mobile |

**Smaller files:** still and spatial scans come with plain pages (`zlib-planes`) or compact pages (`zlib-quant-1`). Compact pages store positions in 14 bits per run of 64 splats, rotations in 30 bits, sizes in 10 bits and opacity, colour and harmonics in 8 bits. They are about a third to a half smaller and look the same. The player reads both and needs version 0.1.15 or later for compact pages. Since 0.1.16 the player also reads `zlib-quant-2`, where the splats share a palette of up to 65,536 sets of harmonics and each stores a 2-byte number instead. That makes a scan with harmonics up to five times smaller than with plain pages, with a small loss in view-dependent colour. Older players refuse a file they cannot read with an error. `node tools/gs_import/compact.mjs in.rigs out.rigs` rewrites an existing archive with compact pages.

**Size:** at scale 1, scans and movies have a radius of 5.9 units around the object's position. Surface clips keep the size in the file. Use a uniform, positive scale.

**Mobile** means any build where `Application.isMobilePlatform` is true.

## Collider

Archives made with **Make collider** in the [browser converter](../../web/convert/README.md#collider) carry one collision mesh, with 5,000 triangles by default. The player adds it as a single `MeshCollider` on a child object, on the same layer as the viewer. It follows the position, rotation and scale of the viewer.

- `Collider` is null until Unity has prepared the mesh, a few frames after `Loaded`. Wait for it before you drop a character into the scan.
- The collider suits things that stand still. Unity does not allow this kind of collider on a moving, non-kinematic Rigidbody.
- The RIGS Converter for Unity cannot make colliders yet.

## Streaming

A web server must answer byte-range requests with exact `206` responses. It must serve the file without compression and without redirects. The player reads the header first, then only the parts it needs (since 0.1.17 up to eight at a time for a spatial scan), and keeps them in a temporary file for looping. That file is deleted when the clip closes.

Files in `StreamingAssets` on Android are inside the APK and have no path. Copy them to `Application.persistentDataPath` first.

## Platforms

| Platform | State |
| --- | --- |
| Windows, Direct3D 11 | Tested |
| Quest 2, Vulkan and OpenXR single-pass | The renderer is tested in the RigsUnity app. This package version has not run on a headset yet. |
| Quest 3, other headsets, Metal, Linux | Not tested |
| Built-in pipeline, HDRP, WebGL, OpenGL ES | Not supported |

For Quest, choose Vulkan, ARM64 and **Single Pass Instanced / Multiview**. With OpenXR 1.11 or newer, enable its **XR Performance Settings** feature so the player can ask for sustained clock speeds. The player has no other dependency on XR packages.

## Good to know

- The splats test against opaque depth and draw before transparent objects. They do not write depth or receive scene lighting.
- A clip that cannot be decoded, or a server that fails for good, raises `Failed` and logs the error.
- Add `RIGS_DEBUG` to the scripting define symbols for a log line every few seconds. `RIGS_INTERNALS` is for the RigsUnity test app only.

## Tests

Add `"testables": ["com.sidequest.creator-sdk.rigs-player"]` to `Packages/manifest.json`, then open **Window → General → Test Runner**. The tests generate their own archives and need a GPU.

## Rebuild the package file

`python packages/RigsPlayer/Build~/pack.py` writes the `.tgz` to `outputs/Player`.

Licence: [MIT](LICENSE.md).
