# BillyBrio defect audit

Baseline `270c86ca`. Each row gives the failure trigger and the corrected behavior. Related symptoms of the same fault share a row. The tests use temporary data. Native game and ImGui paths were checked by tracing the calls and compiling them. Their reproduction steps are also a checklist for in-game testing.

## Projects and autosaves

1. **Deduplication could discard the only valid archive.** A damaged file with the expected name won over a newly verified copy. The verified file now atomically replaces it.
2. **An import could change between load and save.** Replacing a loaded file on disk attached unrelated data to the original content ID. The private copy must match both the original manifest and its payload hashes.
3. **A failed project write moved ownership anyway.** Force the scene write to fail after transfer. The save now rolls back moves, copies and new markers in reverse order.
4. **Companion poses could overwrite actor poses.** An actor called Alice-Companion collided with Alice's companion. Both kinds now reserve names from the same case-insensitive set.
5. **An optional pose error disabled autosave retention.** A failed pose export skipped cleanup and left the last-save indicator stale after a successful scene write. Pose errors are isolated.
6. **A late Save As could reopen a closed project.** Clear a scene while its first save waits on a writer. Both project references were null, so completion selected the old scene. Closing now invalidates outstanding activation requests.
7. **Preview deletion could reach a sibling directory.** A path under Previews-old passed the Previews prefix check. Only files whose parent is the actual preview directory qualify.
8. **A valid but stale project index hid saved files.** Interrupt between writing a project and updating the index. Startup now reconciles the on-disk projects even with a readable index.
9. **Recovery destroyed its good backup.** Recovering from a damaged brio.data would back up that damaged index over brio.data.bak. Only a valid previous index is backed up.
10. **Malformed scene framing could import an empty scene.** A zero or negative chunk count silently produced a blank scene that could replace the current one. Validate the framing, version, lengths and manifest before import.

## MCDF cache and animation checks

11. **One client could delete another's live temporary mods.** Each cache instance now owns an isolated folder under the system temp directory.
12. **A sibling folder was mistaken for the mod root.** ModsExtra matched Mods and prefix replacement produced an invalid path. Check directory boundaries using relative paths.
13. **An empty Penumbra directory threw during bulk lookup.** An empty search string in Replace aborted external-file capture. An absent mod root now falls through to external caching.
14. **Overlapping cache reads could invalidate a list enumerator.** Hash lookup reindexed entries while batch enumeration used the same mutable lists. Both operations now share one lock.
15. **A deleted preferred file hid other valid copies.** Validation now continues through all candidates for a hash.
16. **A changed file could be returned for its old hash.** Reindexing mutated the selected entry without checking its new key. Verify the key again before returning it.
17. **Preserved timestamps hid size changes.** Replacing a mod with a different-length file while keeping its timestamp now triggers rehashing.
18. **Partial external cache copies poisoned retries.** An interrupted copy left a truncated ext file that was trusted forever. Check the cached bytes and publish replacements atomically.
19. **Network files became game swaps.** A UNC path lacked a drive letter and was omitted from the payload. Recognize network roots and preserve both leading separators.
20. **Equivalent replacement sets survived deduplication.** Two aliases enumerated in opposite order compared unequal. Compare sets and use consistent path semantics.
21. **A disappeared actor was read after timeout.** Exhausting the presence wait still proceeded into plugin and skeleton reads. Abort capture instead.
22. **A mixed alias set could skip PAP validation.** Animation detection only looked at the first alias. Inspect all game paths.
23. **Empty binding lists stopped all remaining animation checks.** Max on an empty track list threw. Skip empty lists while validating the rest.
24. **Animation bone validation was one index out.** A skeleton of N bones accepted index N. Compare zero-based indices.
25. **Truncated animation sections reached the native reader.** Validate the Havok section boundaries against the actual stream first.
26. **Missing native animation objects were dereferenced.** Guard the root container, animation container and binding pointers before access.
27. **Parsed Havok resources leaked.** Release the reference returned by the loader in finally, including early exits.
28. **Failed animation parsing was cached as success.** A caught failure wrote an empty or partial result to BonesDictionary, preventing a retry. Fail without populating the cache.
29. **A player could be present without a usable skeleton.** During a redraw the live draw object, skeleton or skeleton handles could be null. Check each before reading bones. This path reads the actor in memory independently of the animation file parser.

## Camera playback

30. **A cutscene overwrote the game's zoom even with FOV disabled.** Writing the active virtual camera's FoV changed native Zoom. Now only the projection hook uses the sampled value, while playback is active and the option is enabled.
31. **Free camera prevented cutscenes from advancing.** Start playback with free camera selected and windows hidden. The free camera branch skipped the entire playback update, including the stop that restores windows. Playback now advances first and free camera supplies the view during a delay.
32. **Stopping a delayed cutscene stopped unrelated animations.** Press Stop before the animation delay expires. Cleanup now uses the actions taken during playback, so changing the checkboxes mid-play also leaves cleanup consistent.
33. **Looping could indefinitely defer actor animation.** Set the animation delay longer than a camera loop. Restarting the stopwatch on every wrap prevented the delay from expiring. Only camera sampling time now wraps, preserving elapsed time and fractional overshoot.
34. **The two camera path controls disagreed about what would play.** Load A from the actor editor, then B from the camera editor. The actor editor still showed A while Play used B. Both use the loaded path and reset state from the same manager.
35. **An unusable camera file displaced a playable one.** A header with no movement was accepted at browse time and only rejected on Play. Validate before replacing the previous camera or interrupting playback.

## Timeline, posing and images

36. **Shortening the timeline left the playhead past the end.** Pause at 90 and shorten to 50. Capture could still write to 90. Clamp the input, move the playhead and apply the new frame.
37. **An empty sequencer violated the ImGui button size requirement.** Opening a trackless host supplied zero height to InvisibleButton, triggering an assertion in checked builds. Give the content area at least one row.
38. **Right-clicking B could delete A.** With A selected, the menu preferred the selection over the clicked key. Clicking outside the selection now retargets it, while clicking within a group keeps that group.
39. **Invisible keys could be selected.** Zoom until a key's center sits just behind the legend. The hit rectangle extended onto the timeline although the key was skipped during drawing. Hit testing and box selection now respect the horizontal drawing bounds.
40. **Keyframe drags drifted at fractional zoom.** Rounding the anchor after every move discarded partial pixels. At 2.4 pixels per frame, ten single-frame steps lost four pixels. Keep a floating-point anchor.
41. **Dropping one keyed channel erased others.** Moving a position key onto a rotation key removed rotation. Merge the untouched channels before deleting the displaced key and refresh the paused view.
42. **Duplicate could create unreachable keys.** Duplicating the last frame, or a key followed by occupied slots up to the end, inserted beyond the playback range. Extend the range to fit within the editor limit and refresh paused interpolation.
43. **At vertical pitch the Euler editor lost orientation.** At ±90 degrees, separate yaw and roll calculations become indeterminate. Retain their combined turn on the yaw axis.
44. **Decomposing a mirrored transform lost its reflection.** All three scale magnitudes were positive, leaving a reflection as an invalid rotation. Preserve a signed axis so the matrix round-trips.
45. **Spawning the same reference image twice reused its entity ID.** The second instance could overwrite the first in the entity map. Each instance now has its own ID and window controls.

## Library

46. **Long filenames could not be found by suffix.** A name of at least 60 characters was shortened for display before searching. Search the full stem as well.
47. **Metadata edits appeared saved after a failed write.** On a read-only destination, the old code changed the displayed fields and closed the dialog. Publish the edited metadata only after the write succeeds, invalidate the cached modification time and leave failed edits open.
48. **Editing a character file silently saved generated tags.** Changing just the description persisted race, gender and tribe from the combined display list. Start the editor with the actual stored tags and derive the rest for display.
49. **A preview decode failure destroyed the stored preview.** If texture creation failed, saving unrelated text wrote a null preview. Retain the original encoded data independently of the texture.
50. **Renaming a tag could delete it.** The old operation wrote a removal, then attempted a second write for the addition. Failure between writes left neither name. Rename in a single atomic file update.

## Verification

Build the Release plugin against Dalamud, set `DALAMUD_HOME` to its assembly directory and run `dotnet run --project Tests/Mcdf` from the repository root.

- `SceneStorage.cs` exercises pending writes, damaged duplicates, changed imports, failed promotion, rotation, project independence, owner deletion and malformed scene framing.
- `CacheChecks.cs` exercises separate cache instances, sibling and absent roots, alternate copies, preserved timestamps, invalidation, damaged copies, concurrent access, UNC paths and alias equality.
- `EditorChecks.cs` exercises PAP bounds, camera loop timing, Euler poles, mirrored matrices, channel collisions, pose naming, long filename search, tag rename and metadata persistence.
- `Program.cs` checks MCDF writing and extraction including both hash formats, missing data, corruption and atomic publication.

These are regression checks for the listed code paths. The full set of 50 scenarios has not been run in FFXIV. In particular, the tests do not attach to native game objects, invoke Havok, emulate user input, or measure live frame timing.
