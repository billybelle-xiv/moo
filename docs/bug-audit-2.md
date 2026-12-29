# Second defect audit

Baseline `07c1ee95`. The first audit and the Nearby appearance change are excluded. Each entry describes a failure case and the change that addresses it. Native and UI scenarios are code-path findings for live testing.

## Actor lifecycle

1. **Stop offered to cancel an irrevocable request.** With one Yoink already submitted to the game, Stop showed one pending even though it only removes queued jobs. Count only cancellable jobs and keep the busy indicator separate.
2. **Predicted slots granted ownership of unrelated actors.** Another plugin could take a predicted slot before arrival and have its actor removed on cleanup. Record ownership on confirmed arrival and update entities that already attached.
3. **The wrong actor could receive a pose.** A different named player entering the expected slot was accepted as long as their name did not begin with Brio. Match the requested name before positioning, freezing or saving the copy.
4. **A full queue left hidden players visible.** Exhausting slots dropped pending jobs without ending their temporary visibility exemptions. Complete discarded jobs and release exemptions on teardown too.
5. **Concurrent copies could hide the source too early.** Completing a Nearby copy cleared an exemption another queued copy of the same player still needed. Release it after the last request.
6. **One animation track could supply multiple playback times.** When multiple controls had the same duration, fallback matching reused an already matched source. Consume each match once.
7. **Short animations snapped to the beginning.** Subtracting a full 30 Hz frame from the end clamped every time on a shorter clip to zero. Clamp to the last representable time before the end.
8. **A player named Brio could be deleted by Clear.** A name prefix alone classified a game actor as plugin-owned. Use recorded ownership or managed spawn flags.
9. **Failed despawns still reverted appearance.** Passing an actor outside the client object manager cleaned it up and published a removal before discovering deletion was impossible. Validate the object and index first.
10. **Despawn callbacks could cause a second deletion.** A subscriber could remove or replace the object during cleanup. Check the slot again before deleting, including during batch cleanup.
11. **Delayed companion drawing used a stale pointer.** A replaced companion could leave an old callback reading freed memory even when the replacement was the same kind. Check the current child address and requested identity at both stages.
12. **Failed creation leaked actor slots.** If the object table could not wrap a newly created actor, creation failed without releasing it. Release the owned slot and discard the registration.

## Library

13. **Rescan jumped to the first file source.** All file roots share an identifier. Resolve roots by directory too, preserving existing file favorite IDs.
14. **Folder links multiplied results.** A link back to an ancestor repeated its contents down to the depth cap. Track actual directory ancestry, which also allows legitimate deep folders.
15. **A delayed reopen displaced a newer import dialog.** Close a modal over the library, then open another before the delayed callback fires. Only the current open request can restore the library.
16. **Import during a scan could act on the previous selection.** Refresh exits while scanning. Invalidate the old selection and results before changing modal type.
17. **Removing a favorite left it in Favorites.** Both heart buttons saved configuration without updating the active filter. Refresh that view when membership changes.
18. **Tag suggestions closed under the pointer.** Focus overwrote the hover result and the lost-focus timeout kept running. Retain suggestions during hover.
19. **Scrolling accumulated preview textures.** All items in the result list stayed marked visible even after scrolling away. Release offscreen previews except the selected item and release remaining previews on close.
20. **Double-click read a file twice.** The normal library loaded the entire item before the default action loaded it again. Only modal callbacks need the separate load.
21. **Applying a long-named pose renamed the actor with an ellipsis.** The filename-as-name option used the shortened UI label. Use the original stem for poses and characters.
22. **The picker emitted empty filter entries.** Trailing and repeated commas generated empty extensions and filter groups. Join the supported extensions with single separators.
23. **A manually entered wrong file type silently failed.** The picker could return another registered type that the callback ignored. Validate against the requested types and report unreadable selections.
24. **Scrolling another window could resize library icons.** A coordinate check ignored overlapping windows. Require hover over the library pane or a child.

## Presets

25. **A new light could inherit a checkmark from a deleted light.** Reusing the same ID kept the old selection. Check the original entity through a weak reference before accepting the ID.
26. **Rapid saves overwrote each other.** Two presets with the same name in one second shared a payload. Give each save a unique filename and preserve legacy shared files until the last reference is removed.
27. **A failed index write produced a phantom preset.** The list already contained the new item and its file remained on disk. Roll back both when the index cannot be saved.
28. **Delete could lose a preset on an index error.** The file was gone before the updated list was durable. Stage deletion, restore on failure and recover staged files still referenced at startup.
29. **Moving a configuration could edit the old copy.** Absolute preset paths still pointed at the old directory. Resolve the saved filename in the current preset folder.
30. **Damaged preset payloads reached the editor.** A declared length larger than the actual data could still return a valid shorter payload. Validate format, exact length, entries and counts before applying anything.
31. **A light set could silently lose a member.** Unavailable lights were filtered out before saving. Report the incomplete set and stop the save.
32. **Failed saves discarded the user's work.** The popup cleared the name and checkmarks even after a disk error. Only clear them on success.
33. **Frozen lights became movable after preset import.** The freeze flag was captured only during scene saving. Capture it in the shared light conversion and apply it to existing and new lights.
34. **Hidden lights came back on when imported onto the selected light.** Only newly created lights followed the preset's visibility. Apply the eye setting to the reused light too.
35. **Camera tags disappeared on a preset round trip.** Save the tag and restore it when applying to either an existing or a new camera. Also restore tags on reused lights.

## Cameras

36. **Cloned orbit cameras rejected game camera presets.** Copies of camera zero retained the special default type, so the type check failed. Assign the ordinary orbit type to copies, including imported copies.
37. **Cloning a free camera at the world origin moved it.** Initializing free mode treated zero as an unset position. Preserve the clone's exact coordinates.
38. **Replacing a previewed camera closed the preview.** The preview pointed at the old camera object. Transfer the reference to the replacement and respect explicit scene preview settings.
39. **Default camera hard locks became soft locks on reload.** Only the outer lock was saved for camera zero. Round-trip its hard lock and color tag with optional metadata, and reset the lock on GPose entry.
40. **Portrait mode ignored disabled keyboard movement.** An empty portrait branch bypassed the movement guard. Apply the same guard in both orientations.
41. **A full camera roll reversed the controls.** The inversion test treated every angle beyond 90 degrees as upside down. Wrap angles before comparing them.
42. **The first movement step used the previous speed.** Switch from a fast camera to a slow one or change speed in the editor. Read the active speed before applying modifiers on each input update.
43. **Changing camera mode during a flight could jump to the origin.** The flight switched to an uninitialized set of interpolation endpoints. Cancel the old flight on mode or focus changes.
44. **A delayed camera switch could steal the view back.** Select another camera within three ticks of startup or focusing. Invalidate queued mode changes on intervening view changes or teardown.
45. **Disabling extended zoom left the camera beyond the game's maximum.** Only the lower bound was enforced. Clamp the distance to both restored limits.

## Lighting and input

46. **Failed light allocation could crash the game.** The native result was dereferenced immediately. Check it before setup and abort both manual creation and import on failure.
47. **New lights broke solo mode.** Solo only hid lights present at the initial click. Include newly created and imported lights while respecting their original hidden state.
48. **Out-of-range bindings accessed native memory outside the keyboard frame.** Validate dynamic key indices before reads and writes and skip unavailable input frames.
49. **Alternate vertical movement keys leaked through to the game.** Rebind the secondary up or down key with free camera input capture enabled. Consume the configured alternate bindings alongside the primary ones.
50. **Free camera could spin when a cutscene ended.** Mouse deltas accumulated while playback supplied the view and skipped free camera updates. Discard pending movement and mouse input while the cutscene controls the camera.

## Verification

The regression harness in `Tests/Mcdf` covers submitted versus cancellable copies, deep folders and ancestor links (Linux), same-name presets, moved preset folders, truncation, shared deletion, default camera metadata, rotation wrap, input reset and native key bounds. Run it against the Release plugin with `DALAMUD_HOME` set to the matching dependencies. The scenarios involving live game objects, GPose timing and ImGui interaction still need in-game testing.
