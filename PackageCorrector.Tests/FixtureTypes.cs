// Types compiled into this test assembly are used as the managed .dll metadata fixture.
// The test runner copies this assembly to temporary locations with a sibling .meta file.

namespace TMPro
{
    public sealed class TextMeshProUGUI
    {
    }
}

namespace Game.UI
{
    public sealed class InventoryPanel
    {
    }

    public sealed class SettingsAsset
    {
    }
}

namespace Game.Legacy
{
    public sealed class BrokenDllOnly
    {
    }
}

namespace Game.Real
{
    public sealed class FallbackUnique
    {
    }
}

namespace Game.World
{
    public sealed class AmbiguousName
    {
    }
}

namespace Game.Other
{
    public sealed class AmbiguousName
    {
    }
}

namespace UnityEngine
{
    public sealed class Object
    {
    }
}

public sealed class GlobalThing
{
}
