# Changelog

## 0.1.17

- Spatial scans that stream from a web server sharpen much sooner: the player now fetches up to eight pages at a time instead of one. On a PC, a 179 MB scan on a public file server had all the detail of its first view after 1.2 to 1.4 seconds, against 15 to 16 seconds before. Files on the device still load one page at a time, and so do movies.
- Not measured yet: streaming on Quest 2.

## 0.1.16

- New: reads pages with a shared harmonics palette (`zlib-quant-2`). The browser converter and the Unity converter write them by default for scans with harmonics. Church went from 1,077 MB to 580 MB (2,065 MB with plain pages), Lioness from 156 MB to 61 MB (307 MB). Against the plain archive, pictures in the Unity player measured 37 to 45 dB for Church and 33 to 39 dB for Lioness; side by side no difference was visible.
- Not measured yet: palette pages on Quest 2.

## 0.1.15

- New: reads compact pages (`zlib-quant-1`) in still and spatial scans. The converters write them by default. Files are about a third to a half smaller: a 2,000,000-splat scan without harmonics went from 78.8 MB to 51.0 MB, a 4,740,289-splat scan from 166.7 MB to 106.8 MB. Older archives play as before.
- Quest 2, 19 December 2026, Church route of 1,800 frames run as plain, compact, compact, plain: 71.8 fps, 14.2 ms at the 95th percentile and one late frame in all four runs. Pages loaded 19,502 to 19,585 times in each, with 2.7 to 2.8 pages missing on average. The compact Church is 1,077 MB instead of 2,065 MB. How it looks in the headset was not compared.

## 0.1.14

- New: the Scene view and the Game view show the clip as soon as you choose a file, without play mode. Turn off **Show In Edit Mode** on a player to stop this. Movies show their first frame, and colliders are still made in play mode only.
- An object that is hidden with the eye in the Hierarchy, or lies outside an open prefab, is no longer drawn in the Scene view.
- Fixed: with two or more players in a scene, all clips disappeared in the editor after the scene or project was saved.

## 0.1.13

- Fixed: with `Auto`, a change of the render scale on a headset was followed by more steps down, to the lowest scale. The stall of the change itself counted as a slow GPU. Seen on Quest 2.
- Where the headset reports no GPU time, as on Quest 2, a single slow half second no longer lowers the quality, and a spatial scan no longer raises the render scale above 0.52. Every change of the scale stalls the headset for a moment. Up to 87,500 splats are still reached there, 100,000 not.
- Fixed: clips that open elsewhere in the scene no longer lower the quality of a scan that is already shown.

## 0.1.12

- New: `RigsScene.Quality`, a slider from performance (0) to quality (1). It limits how far splats and resolution go up. The frame rate of the display always comes first.
- Spatial scans are no longer limited to 62,500 splats: up to 100,000 on Quest 2, 150,000 on faster headsets and 400,000 on a PC. Fine detail reaches further as the limit rises.
- With `Auto`, spatial scans follow the frame rate, on headsets and on a PC. They can also lower the render scale below the old fixed 0.52 on mobile, or raise it up to 0.7, and 1 on faster headsets.
- `Fixed` with a `VisibleBudget` above 62,500 now works for spatial scans.
- The graphics chip decides the device profile, so a PC build that runs on a headset no longer counts as a desktop.
- In a scene with several players and a spatial scan, the shared budget follows the limit of that scan.

## 0.1.11

- Several players in one scene now share one splat budget and are sorted and drawn together, so scans that overlap blend correctly. One player on its own draws as before.
- Still scans get smaller versions of themselves in memory when a scene has several players. Far objects use a few hundred splats, and very small ones are left out.
- New: `RigsScene.Budget`, the splats that all players draw together, and `Importance` on the player, its weight when they divide them.
- Objects behind level geometry are skipped in scenes with baked occlusion culling.
- With many players, clips open two at a time, the largest and most important ones first.
- On mobile, a still scan beside other players no longer lowers the render scale further than a spatial scan does.

## 0.1.10

- Spatial scans: loaded detail waits less for room on display while you move. When some waits, up to 4,000 splats of the budget go to the fades until it has caught up.
- Choosing what to load takes about a third less time, and no longer holds up the thread that reads chunks.

## 0.1.9

- Streams: a range whose data stops arriving is given up after 15 seconds without progress and tried again, like a failed request. Mono's HttpClient never times out a body that stops, so the clip used to wait for good, and closing it left its reader thread behind. A connection lost during a range is tried again too; it used to end the clip. The host name is looked up on its own before each request, so a lookup that hangs ends at the same deadline.
- Local files are opened with delete sharing, so the app that owns a file can delete it while it plays. Windows refused that until the player closed the file.
- Outside Windows, a stream's session file no longer outlives an app that is killed: its name is removed as soon as it is open.

## 0.1.8

- Spatial scans: detail arrives sooner while you move. A frame now takes up to 96 small chunks (4,096 splats) instead of at most 10, and unpacking a chunk takes about half the time.
- Chunks for the place the head is moving to load ahead of time, and chunks that have been out of use for a while are dropped early, so new ones do not wait for room. Scans opened over a network fetch no further ahead than before.
- Dropping a chunk no longer searches the whole scan, and choosing what to load takes less time on the main thread.

## 0.1.7

- Spatial scans: large distant splats, such as sky, no longer fade in and out near the edge of the view as the head turns.
- During a turn, cells that are about to come into view enter early, so new parts of the scan do not appear late.

## 0.1.6

- Archives can carry one collision mesh, made with **Make collider** in the browser converter. The player adds it as a single `MeshCollider` on a child object. `CreateCollider` turns that off and `Collider` returns the component. Older players still open these archives and ignore the mesh.

## 0.1.5

- Spatial scans: distant sky and trees no longer vanish in one frame while they still reach into the view. Distant cells also keep their level when the splat budget changes with head motion.
- When fades exceed the splat cap by a little, the smallest sufficient fade is cut short instead of the first one found.

## 0.1.4

- On Quest the splats no longer break URP's single native render pass. The selection and sort is recorded before the camera draws anything, and the draw declares foveation and multiview render regions as URP's own passes do. A compute pass between the opaque and transparent passes, or a draw with other foveation, ends the native render pass, and with a memoryless MSAA target the picture drawn so far is lost.
- A clip that fails is logged as an error, not an exception, so an app that treats logged exceptions as its own faults doesn't report a bad file or a dead stream as one. `Failed` still carries the exception.

## 0.1.3

- The converter preview now needs RIGS Converter 1.3.1 or newer, whose package name is `com.sidequest.creator-sdk.rigs-converter`.

## 0.1.2

- The package name is now `com.sidequest.creator-sdk.rigs-player`. Remove `com.sidequest.rigs.player` from a project before you install this version.

## 0.1.1

- Curve-coded movies now use the profile name `anim-1`. Files with the old name `mint-gs-1` still play. Version 0.1.0 cannot open files with the new name.

## 0.1.0

First release as a package. The player comes from the RigsUnity test app.

- One component, `RigsPlayer`, opens every archive profile from a file, an address or an embedded asset.
- Public properties and methods for playback, quality and detail. Most changes apply without reopening the clip.
- `Loaded` and `Failed` events.
- Seeking in frame movies goes straight to the target.
- **RIGS → Add to URP renderer** and **RIGS → Create viewer**, plus a warning in the inspector when the renderer feature is missing.
- Builds contain only the shader variants that the player can select.
