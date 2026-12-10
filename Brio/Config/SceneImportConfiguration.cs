namespace Brio.Config;

public class SceneImportConfiguration
{
    public bool ApplyModelTransform { get; set; } = true;

    // When a scene was saved in the same zone you're loading it in, put every
    // actor, light and object back at its exact saved world position instead
    // of placing them relative to where your character is standing.
    public bool UseExactWorldPositions { get; set; } = true;

    // When loading a scene (with actors), clear out everything that isn't part
    // of it: Brio-spawned actors, cameras, lights and props are removed, and
    // other players / NPCs left over from the open world are hidden until you
    // leave GPose.
    public bool OnlyLoadSceneEntities { get; set; } = true;

    public ScenePoseTransformType PositionTransformType { get; set; } = ScenePoseTransformType.Difference;
    public ScenePoseTransformType RotationTransformType { get; set; } = ScenePoseTransformType.Absolute;
    public ScenePoseTransformType ScaleTransformType { get; set; } = ScenePoseTransformType.Absolute;
}

public enum ScenePoseTransformType
{
    Ignore,
    Difference,
    Absolute
}
