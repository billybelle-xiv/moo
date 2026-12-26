using Brio.Config;
using Brio.Core;
using Brio.Entities.Core;
using Brio.Services.MediatorMessages;
using System.Collections.Generic;

namespace Brio.Services;

public class HistoryService(ConfigurationService configurationService, Mediator mediator)
{
    public bool CanUndo(EntityId id) => GetStacks(id).Undo.Count is not 0 and not 1;
    public bool CanRedo(EntityId id) => GetStacks(id).Redo.Count > 0;

    // ---------- Compare: flips between how it was before you changed anything and how it is now ----------

    public bool IsShowingBefore(EntityId id) => GetStacks(id).ShowsBefore;

    public bool CanCompare(EntityId id)
    {
        var stacks = GetStacks(id);
        return stacks.ShowsBefore || (stacks.Before is { } before && stacks.Undo.TryPeek(out var now) && !ReferenceEquals(before, now));
    }

    public void ToggleBefore(EntityId id)
    {
        if(!CanCompare(id))
            return;
        var stacks = GetStacks(id);
        if(stacks.ShowsBefore)
        {
            EndBefore(id, stacks);
            if(stacks.Undo.TryPeek(out var now))
                now.Owner.ApplyState(now.State);
            return;
        }
        stacks.Before!.Owner.ApplyState(stacks.Before.State);
        BeforeView.Begin(id, () => ToggleBefore(id));
        stacks.ShowsBefore = true;
    }

    /// <summary>From here on, "before" is how it is right now.</summary>
    public void CompareFromHere(EntityId id)
    {
        if(IsShowingBefore(id))
            ToggleBefore(id);
        var stacks = GetStacks(id);
        if(stacks.Undo.TryPeek(out var now))
            stacks.Before = now;
    }

    // Changing something while "before" shows is simply the next step: undo still has everything.
    private static void EndBefore(EntityId id, EntityStacks stacks)
    {
        if(!stacks.ShowsBefore)
            return;
        stacks.ShowsBefore = false;
        BeforeView.End(id);
    }

    public void Snapshot(EntityId id, IHistoryCompatible owner, object state)
    {
        var stacks = GetStacks(id);
        EndBefore(id, stacks);
        var undoStackSize = configurationService.Configuration.Posing.UndoStackSize;
        if(undoStackSize <= 0)
        {
            stacks.Undo.Clear();
            stacks.Before = null;
            stacks.Redo.Clear();
            mediator.Publish(new EntityStateCommittedMessage(id));
            return;
        }

        stacks.Redo.Clear();

        if(stacks.Undo.Count == 0)
            stacks.Undo.Push(new Entry(owner, owner.CaptureInitialState()));
        stacks.Before ??= stacks.Undo.Peek();

        stacks.Undo.Push(new Entry(owner, state));
        stacks.Undo = stacks.Undo.Trim(undoStackSize + 1);

        mediator.Publish(new EntityStateCommittedMessage(id));
    }

    public void Undo(EntityId id)
    {
        var stacks = GetStacks(id);
        EndBefore(id, stacks);
        if(stacks.Undo.TryPop(out var popped))
            stacks.Redo.Push(popped);

        if(stacks.Undo.TryPeek(out var applicable))
            applicable.Owner.ApplyState(applicable.State);
    }

    public void Redo(EntityId id)
    {
        var stacks = GetStacks(id);
        EndBefore(id, stacks);
        if(stacks.Redo.TryPop(out var popped))
        {
            stacks.Undo.Push(popped);
            popped.Owner.ApplyState(popped.State);
        }
    }

    public void Forget(EntityId id)
    {
        BeforeView.End(id);
        _stacks.Remove(id);
    }

    public void ClearRedo(EntityId id) => GetStacks(id).Redo.Clear();

    private readonly Dictionary<EntityId, EntityStacks> _stacks = [];

    private EntityStacks GetStacks(EntityId id)
    {
        var found = FindStacks(id);
        if(found.ShowsBefore && !BeforeView.IsOpen(id))
            found.ShowsBefore = false; // you left GPose meanwhile
        return found;
    }

    private EntityStacks FindStacks(EntityId id)
    {
        if(!_stacks.TryGetValue(id, out var stacks))
        {
            stacks = new EntityStacks();
            _stacks[id] = stacks;
        }
        return stacks;
    }

    private class EntityStacks
    {
        public Stack<Entry> Undo = [];
        public Stack<Entry> Redo = [];
        public Entry? Before; // what the compare eye goes back to
        public bool ShowsBefore;
    }

    private record Entry(IHistoryCompatible Owner, object State);
}
