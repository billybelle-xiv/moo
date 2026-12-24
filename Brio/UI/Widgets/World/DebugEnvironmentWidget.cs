using Brio.Capabilities.World;
using Brio.Game.World;
using Brio.UI.Controls.Stateless;
using Brio.UI.Widgets.Core;
using Dalamud.Bindings.ImGui;

namespace Brio.UI.Widgets.World;

public class DebugEnvironmentWidget(DebugEnvironmentCapability capability) : Widget<DebugEnvironmentCapability>(capability)
{
    public override string HeaderName => "Debug";

    public override WidgetFlags Flags => Capability.IsDebug ? WidgetFlags.DrawBody : WidgetFlags.None;

    override unsafe public void DrawBody()
    {
        if(ImBrio.ToggelButton("isParticleSystemEnabled", Capability.Environment.isParticleSystemEnabled))
            Capability.Environment.isParticleSystemEnabled = !Capability.Environment.isParticleSystemEnabled;

        if(ImBrio.ToggelButton("IsEnvironmentOverride", Capability.Environment.IsEnvironmentOverride))
            Capability.Environment.IsEnvironmentOverride = !Capability.Environment.IsEnvironmentOverride;

        if(ImBrio.ToggelButton("customParticlesEnabled", Capability.Environment.customParticlesEnabled))
            Capability.Environment.customParticlesEnabled = !Capability.Environment.customParticlesEnabled;

        var env = BrioEnvManager.Instance();
        if(env == null) return;

        ImBrio.VerticalPadding(5);

        ImBrio.FillSlider("###11"u8, ref env->EnvState.EnvironmentLighting.Unknown1, 0.0f, 100f);
        ImBrio.AttachToolTip("EnvironmentLighting.Unknown1");
        ImBrio.FillSlider("###21"u8, ref env->EnvState.EnvironmentLighting.Unknown2, 0.0f, 100f);
        ImBrio.AttachToolTip("EnvironmentLighting.Unknown2");
        ImBrio.FillSlider("###31"u8, ref env->EnvState.EnvironmentLighting.LightDistance, 0.0f, 100f);
        ImBrio.AttachToolTip("EnvironmentLighting.LightDistance");
        ImBrio.FillSlider("###41"u8, ref env->EnvState.EnvironmentLighting.Unknown4, 0.0f, 100f);
        ImBrio.AttachToolTip("EnvironmentLighting.Unknown4");

        ImBrio.VerticalPadding(3);

        ImBrio.FillSlider("###13"u8, ref env->EnvState.Rain.Unknown1, 0.0f, 100f);
        ImBrio.AttachToolTip("Rain.Unknown1");
        ImBrio.FillSlider("###23"u8, ref env->EnvState.Rain.Unknown2, 0.0f, 100f);
        ImBrio.AttachToolTip("Rain.Unknown2");
        ImBrio.FillSlider("###33"u8, ref env->EnvState.Rain.Unknown3, 0.0f, 100f);
        ImBrio.AttachToolTip("Rain.LightDistance");

        ImBrio.VerticalPadding(3);

        ImBrio.FillSlider("###14"u8, ref env->EnvState.Particles.Unknown1, 0.0f, 100f);
        ImBrio.AttachToolTip("Particles.Unknown1");

        ImBrio.VerticalPadding(5);

        ImGui.Text("EnvManager:"u8);
        Capability.DynamisIPC.DrawPointer(&env);

        ImGui.Text("EnvState:"u8);
        Capability.DynamisIPC.DrawPointer(&env->EnvState);

        ImBrio.VerticalPadding(5);

        ImGui.Text("EnvironmentLighting:"u8);
        Capability.DynamisIPC.DrawPointer(&env->EnvState.EnvironmentLighting);
        ImGui.Text("Stars:"u8);
        Capability.DynamisIPC.DrawPointer(&env->EnvState.Stars);
        ImGui.Text("Fog:"u8);
        Capability.DynamisIPC.DrawPointer(&env->EnvState.Fog);
        ImGui.Text("Clouds:"u8);
        Capability.DynamisIPC.DrawPointer(&env->EnvState.Clouds);
        ImGui.Text("Rain:"u8);
        Capability.DynamisIPC.DrawPointer(&env->EnvState.Rain);
        ImGui.Text("Particles:"u8);
        Capability.DynamisIPC.DrawPointer(&env->EnvState.Particles);
        ImGui.Text("Wind:"u8);
        Capability.DynamisIPC.DrawPointer(&env->EnvState.Wind);
    }
}
