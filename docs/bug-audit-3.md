# Third BillyBrio defect audit

Baseline `463b4dc9` (official v1.1.81). These scenarios are separate from the first two audits and the recent MCDF thread fix. Each lists a trigger, the observed code path and the change. Native and UI scenarios need live verification.

## MCDF saves and loads

1. **Failed saves reported success to callers.** Use a read-only destination. SaveOrSay discarded the false result and ActorAppearanceCapability.SaveMcdf returned Success to callers awaiting completion. Propagate the result.
2. **Locked looks suppressed unrelated save errors.** Fail an export on a Glamourer-locked actor. The lock check silenced the toast even though capture now permits locks. Report the failure regardless of lock status.
3. **Cleanup could run during a save.** Start two exports and finish the newer one first. IsSavingMCDF checked only the last task. Count all outstanding exports and route target and self exports through the same tracker.
4. **A second load could slip in during header I/O.** Start opening a large MCDF and immediately load another. Busy status originally began after the header and target checks. Include those steps in the application count.
5. **A rejected load cleared another operation's loading indicator.** The early busy return ran an unconditional finally. Clear only when that call started the indicator.
6. **Reopening Save MCDF could redirect an unfinished request.** Open another player's context menu during capture. Open reset the busy flag and the completion read the new player's fields. Keep the active request and capture the original identity.
7. **The no-overwrite popup could overwrite a file.** Create the destination between the filename check and verification. Pass overwrite=false to the final atomic move, including for timestamped names.
8. **Windows device names broke popup saves.** Enter CON or LPT1. Apply the common Windows filename rules after sanitizing the player's name.

## Timing, cameras and pose import

9. **Deferred operations exceeded their attempt limit.** RunUntilSatisfied with one attempt polled three times, allowing late success after expiry. Count from the first poll and stop at the limit.
10. **Camera naming crashed in long sessions.** Create and delete until ID 2000. ToWords indexed element 20 in a 20-element array. Use numeric labels outside the supported word range.
11. **Invalid speed values reached the native animation timeline.** IPC SetActorSpeed accepted infinity and NaN. Reject nonfinite speed before changing playback.
12. **Invalid IPC transforms corrupted actor poses.** A zero relative quaternion normalizes to NaN. Check the composed transform and normalize valid rotations before applying.
13. **IPC reported missing pose files as loaded.** ImportPose caught the read error and LoadPoseFromFile returned true. Return the file read result.
14. **The same pose imported differently from IPC JSON and disk.** Disk imports used the interactive rotation-only filter while JSON used the IPC filter. Use IPC options for both.
15. **Standalone prop or ornament poses were rejected.** The empty-pose test counted only body and weapon dictionaries even though the importer supports both additional slots. Include them.
16. **Exact placement skipped the world origin.** Save a scaled actor at (0,0,0) and reload with relative position defaults. Recognize an explicit absolute transform by its rotation and scale even at zero position.

## Catalog and metadata

The metadata editor is a debug tab. Its backing stores also supply the regular catalog.

17. **An unreadable metadata file could block startup.** Lock PathStore.user.bpath during initialization. File reads now happen inside the guarded loader.
18. **Plugin store edits disappeared after restart.** The editable plugin store used an empty save path and always loaded embedded data. Persist a local plugin store and fall back to bundled data when absent.
19. **Disk errors left phantom catalog changes.** Save, delete or merge on an unwritable directory. Stage changes and publish them only after a successful write.
20. **A failed export could truncate an existing backup.** Direct writes replaced the destination before completion and Reveal tracked the failed output. Use a staged write and update Reveal only on success.
21. **Invalid catalog framing was accepted.** Change the format version or overstate the payload size. The reader ignored the version and accepted a short read. Verify both before decoding.
22. **Malformed metadata could break subsequent searches.** A null name or tag list reached the search predicate. Validate the entire store before loading or merging it.
23. **Metadata rows could show the wrong store.** Give a path different user and plugin names. The list used user precedence even when editing the plugin entry. Display the selected store's actual record.
24. **Switching to VFX retained the old model path.** Preview then sent a model to the VFX loader. Reset the selected asset and editor on a kind change.
25. **Reselecting the same item discarded unsaved edits.** Clicking the active row or store button reloaded a clone. Ignore redundant selection events.
26. **Add fields carried values into another asset.** Type a pending tag or territory and select another path. Clear the pending inputs when loading the editor.
27. **Repeated Preview left untracked world objects.** Only the newest handle was retained. Release the previous preview and discard late completions on replacement or close.
28. **Catalog search stayed stale after metadata changes.** Remove a search-matching tag, save, and the old result remained until the query changed. Refresh both filtered lists after edits and imports.
29. **Import and export callbacks used a mutable destination.** Switching stores while a file dialog was pending could target the other store. Bind the store when opening the dialog.
30. **Disabling debug mode could leave the hidden editor active.** With tab six selected, the tab vanished but the switch still dispatched it. Reset out-of-range tab selections.

## World objects and effects

31. **Failed native creation left a ghost object.** A failed allocation still produced a managed wrapper that the service registered as a successful spawn. Check validity before attaching it and return failure to the loader.
32. **An effect could spawn after leaving GPose.** Exit while the catalog reads the effect duration. Recheck GPose inside the framework callback before creating the object.
33. **Scene merges silently skipped conflicting map edits.** Load a scene that targets an already edited map piece. Route the conflict through the missing-object callback so exact-position imports can report it.
34. **Slow effects lost speed and intensity settings.** When the resource took more than five frames to load, the setters had no effect. Wait up to 600 attempts for the resource before restoring these settings.
35. **Delayed restore could modify a replacement asset.** Change the model while the original object's visibility or color update is pending. Check the original address and asset path before applying it.
36. **Furniture copies picked up later edits to the source.** Change a stain while the copy loads. Snapshot color, stain and opacity at the time of duplication.
37. **A ten-second effect was treated as endless.** An end time of 540 frames plus the 60-frame tail equaled the endless sentinel. Determine looping independently of scrub duration, including for mixed timelines.
38. **An old effect could suppress a later caster-binding warning.** After the final instance was removed, the path still appeared in the freed set. Retire that marker when the last instance goes away.
39. **New Sparks could replay an unbounded number of frames.** Trigger it after prolonged playback. Clamp elapsed playback to the 1,800-step scrub limit before integer conversion.
40. **A stationary effect paused when Start Without Speed was enabled.** An earlier movement remained pending while the option was off. Consume the movement flag on each update.
41. **A repeat interval could display correctly but never fire in practice.** A saved interval above 3,600 seconds used the raw value for the first deadline. Schedule using the same bounded value the editor displays.
42. **Repeated destruction could free the same native object twice.** Calling Destroy followed by Dispose left the original pointer usable for a second cleanup. Invalidate the handle during destruction and guard repeated calls.

## Scene loading

43. **An empty import could erase the current scene.** Uncheck every category with Override Current Scene enabled. Reject the import before clearing anything.
44. **Save could overwrite the previous project after a scene replacement.** Restore an autosave or replace the scene without importing actors. Notify the project system on destructive clears so it releases the old destination.
45. **Two imports could interleave their actor lists.** Start a second import during the first five ticks before actors appear. Reserve the load immediately and reject overlapping requests.
46. **Timed-out actors still received appearance data.** The spawn callback ignored its readiness result. Allow more time, check readiness and confirm the attached actor before applying data. Report failures and finish pending work.
47. **An old scene could hide players after a clear or GPose restart.** Deferred visibility work survived the original load. Check the scene generation and GPose session before executing it.
48. **A mount pose could land on the previous minion.** The companion callback accepted any child, even on timeout. Require readiness and match the intended companion kind and ID.
49. **A failed late pose restore could stall autosaves.** An exception during expression or transform restoration skipped actor completion until the 3,600-tick fallback. Finalize pending actor work even on failure.
50. **Customize+ retries could undo a newer appearance.** Change profiles or load an MCDF before the delayed retries. Recheck actor attachment, profile identity, override state and MCDF ownership before retrying.

## Verification

The local Release build and Tests/Mcdf suite cover compilation and selected regressions. Automated checks include concurrent save collisions, busy-load rejection, camera numbering, prop and ornament poses, placement at the world origin, catalog validation and rollback, effect duration and repeat bounds. The suite does not reproduce the native game engine. Verify delayed scene loads, object destruction, catalog dialogs and effect playback in GPose.
