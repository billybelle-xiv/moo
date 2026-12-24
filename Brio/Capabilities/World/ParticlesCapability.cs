using Brio.Capabilities.Core;
using Brio.Entities.Core;
using Brio.UI.Widgets.World;

namespace Brio.Capabilities.World;

public class ParticlesCapability : Capability
{
    public ParticlesCapability(Entity parent) : base(parent)
    {
        Widget = new ParticlesWidget(this);
    }
}
