using Brio.Game.Actor.Extensions;
using Brio.Game.Core;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using System;
using System.Threading.Tasks;

namespace Brio.Game.Actor;

public class ActorRedrawService(IFramework framework, IObjectTable objectTable)
{
    public delegate void ActorRedrawEventDelegate(IGameObject go, RedrawStage stage);

    public event ActorRedrawEventDelegate? ActorRedrawEvent;

    private readonly IFramework _framework = framework;
    private readonly IObjectTable _objectTable = objectTable;

    public Task<RedrawResult> RedrawObjectByIndex(int objectIndex)
    {
        var actor = _objectTable[objectIndex];
        if(actor == null)
            return Task.FromResult(RedrawResult.Failed);

        return Redraw(actor);
    }

    public async Task<RedrawResult> Redraw(IGameObject go)
    {
        int index = go.ObjectIndex; // remembered: the character may be gone by the time we log it
        var stillThere = WatchObject(go);
        Brio.Log.Info($"Beginning Brio redraw on gameobject {index}...");
        DisableDraw(go);
        try
        {
            ActorRedrawEvent?.Invoke(go, RedrawStage.Before);
            await DrawWhenReady(go);
            await WaitForDrawing(go);
            if(!await _framework.RunOnFrameworkThread(stillThere))
            {
                Brio.Log.Info($"Gameobject {index} was removed by the game while redrawing it.");
                return RedrawResult.Failed;
            }
            ActorRedrawEvent?.Invoke(go, RedrawStage.After);
            Brio.Log.Debug($"Brio redraw complete on gameobject {index}.");
            return RedrawResult.Full;
        }
        catch(Exception e)
        {
            Brio.Log.Error(e, $"Brio redraw failed on gameobject {index}.");
            return RedrawResult.Failed;
        }
    }

    public async Task RedrawAndWait(IGameObject go)
    {
        int index = go.ObjectIndex;
        Brio.Log.Info($"Beginning Brio RedrawAndWait on gameobject {index}...");
        try
        {
            DisableDraw(go);

            var stillThere = WatchObject(go);
            _ = DrawWhenReady(go);

            var start = DateTime.Now;
            do
            {
                if(await _framework.RunOnFrameworkThread(() => !stillThere() || IsDrawing(go)))
                {
                    Brio.Log.Debug($"Brio RedrawAndWait complete on gameobject {index}.");

                    return;
                }

                await Task.Delay(200);
            } while(go.IsValid() && (DateTime.Now - start).TotalSeconds < 3);
        }
        catch(Exception e)
        {
            Brio.Log.Error(e, $"Brio RedrawAndWait failed on gameobject {index}.");
        }
    }

    /// <summary>
    /// BillyBrio: tells you, frame by frame, whether the game still has this character. The game can delete
    /// one while we're waiting for it (logging out, a disconnect, leaving GPose), and reading it after that
    /// crashes the game. Only looks at the game's own list, never at the character itself.
    /// </summary>
    private Func<bool> WatchObject(IGameObject go)
    {
        var address = go.Address;
        // Characters the game doesn't list (rare) can't be watched: those only get the basic check.
        bool wasListed = _framework.IsInFrameworkUpdateThread && IsListed(address);
        return () =>
        {
            if(address == 0 || !go.IsValid())
                return false;
            bool listed = IsListed(address);
            wasListed |= listed;
            return listed || !wasListed;
        };
    }

    private bool IsListed(nint address)
    {
        for(int i = 0; i < _objectTable.Length; i++)
            if(_objectTable.GetObjectAddress(i) == address)
                return true;
        return false;
    }

    public unsafe bool IsDrawing(IGameObject go)
    {
        var native = go.Native();
        if(native is null) return false;
        return native->RenderFlags == 0x00;
    }

    public unsafe void DisableDraw(IGameObject go)
    {
        if(!go.IsValid())
            return;

        var native = go.Native();
        native->DisableDraw();
    }

    public unsafe void EnableDraw(IGameObject go)
    {
        if(!go.IsValid())
            return;

        var native = go.Native();
        native->EnableDraw();
    }

    public unsafe Task DrawWhenReady(IGameObject go)
    {
        var stillThere = WatchObject(go);
        return _framework.RunUntilSatisfied(
           () => !stillThere() || go.Native()->IsReadyToDraw(), // gone: stop waiting
           (_) =>
           {
               if(stillThere())
                   EnableDraw(go);
           },
           100,
           dontStartFor: 2
       );
    }

    public unsafe Task WaitForDrawing(IGameObject go)
    {
        var stillThere = WatchObject(go);
        int waited = 0;
        return _framework.RunUntilSatisfied(
           () =>
           {
               if(!stillThere())
                   return true; // gone: stop waiting

               var drawObject = go.Native()->DrawObject;
               if(drawObject == null)
                   return false;

               // BillyBrio: someone hidden never becomes visible. Once their model is there, there's nothing left to wait for.
               return drawObject->IsVisible || ((++waited > 45 || OverworldHideService.IsClearedActor(go)) && go.Native()->IsReadyToDraw());
           },
           (_) => { },
           100,
           dontStartFor: 2
           );
    }

    public enum RedrawResult
    {
        NoChange,
        Optmized,
        Full,
        Failed
    }

    public enum RedrawStage
    {
        Before,
        After
    }
}
