using Brio.Capabilities.Actor;
using Brio.Capabilities.Core;
using Brio.Capabilities.World;
using Brio.Capabilities.WorldObjects;
using Brio.Entities.Camera;
using Brio.Entities.Core;
using Brio.UI.Widgets.Folder;
using System.Collections.Generic;

namespace Brio.Capabilities.Folder;

public class FolderCapability : Capability
{
    public FolderEntity FolderEntity { get; }

    public FolderCapability(FolderEntity parent) : base(parent)
    {
        FolderEntity = parent;

        Widget = new FolderWidget(this);
    }

    public void ToggleChildrenVisibility()
    {
        FolderEntity.AreChildrenHidden = !FolderEntity.AreChildrenHidden;
        ApplyVisibilityToChildren(FolderEntity.Children, FolderEntity.AreChildrenHidden);
    }

    private static void ApplyVisibilityToChildren(IReadOnlyCollection<Entity> children, bool dohide)
    {
        foreach(var child in children)
        {
            child.SetVisibility(!dohide);

            if(child.Children.Count > 0)
                ApplyVisibilityToChildren(child.Children, dohide);
        }
    }

    public void DeleteFolderReturnChildren()
    {
        var parent = FolderEntity.Parent;
        if(parent == null) return;

        var childCopy = new List<Entity>(FolderEntity.Children);

        if(FolderEntity.AreChildrenHidden)
        {
            ApplyVisibilityToChildren(childCopy, false);
            FolderEntity.AreChildrenHidden = false;
        }

        foreach(var child in childCopy)
            FolderEntity.EntityManager.MoveEntity(child, parent);

        parent.EntityManager.DetachEntity(FolderEntity, false);
    }

    public void DeleteFolderDestroyChildren()
    {
        DestroyChildren(FolderEntity, FolderEntity.Parent);

        FolderEntity.EntityManager.DetachEntity(FolderEntity, true);
    }

    /// <summary>What can't be deleted (your own character, the default camera) moves out of the folder instead.</summary>
    private static void DestroyChildren(FolderEntity folder, Entity? outside)
    {
        var entities = folder.EntityManager;
        foreach(var child in new List<Entity>(folder.Children))
        {
            // this is hacky
            try
            {
                if(child is FolderEntity inner)
                {
                    DestroyChildren(inner, outside);
                }
                else if(child is CameraEntity camera)
                {
                    if(camera.IsDefaultCamera)
                    {
                        if(outside is not null)
                            entities.MoveEntity(child, outside);
                        continue;
                    }
                    if(camera.VirtualCameraManager.DestroyCamera(camera.CameraID))
                        continue;
                }
                else if(child.TryGetCapability<ActorLifetimeCapability>(out var actor))
                {
                    if(!actor.CanDestroy)
                    {
                        if(outside is not null)
                            entities.MoveEntity(child, outside);
                        continue;
                    }
                    actor.Destroy();
                }
                else if(child.TryGetCapability<LightLifetimeCapability>(out var light))
                    light.Destroy();
                else if(child.TryGetCapability<WorldObjectLifetimeCapability>(out var worldObj))
                    worldObj.Destroy();

                entities.DetachEntity(child, true);
            }
            catch(System.Exception ex)
            {
                Brio.Log.Warning(ex, "Couldn't delete something in a folder.");
            }
        }
    }
}
