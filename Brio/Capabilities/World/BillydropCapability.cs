using Brio.Capabilities.Core;
using Brio.Entities.Core;
using Brio.UI.Widgets.World;

namespace Brio.Capabilities.World;

public class BillydropCapability : Capability
{
    public BillydropCapability(Entity parent) : base(parent)
    {
        Widget = new BillydropWidget(this);
    }
}
