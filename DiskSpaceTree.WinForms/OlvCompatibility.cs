using System.Reflection;

namespace DiskSpaceTree.WinForms;

/// <summary>
/// Compatibility fixes for running ObjectListView 2.9.x on modern .NET (Windows Forms).
/// </summary>
internal static class OlvCompatibility
{
    /// <summary>
    /// ObjectListView's VirtualObjectListView sets the row count by reflecting into
    /// System.Windows.Forms.ListView's private "virtualListSize" field. .NET renamed
    /// that field to "_virtualListSize", so the lookup returns null and the resulting
    /// NullReferenceException is silently swallowed inside SetVirtualListSize — the
    /// list then stays at zero rows and the tree never displays anything.
    /// Inject the correct FieldInfo before the control is used.
    /// </summary>
    public static void PatchVirtualListSizeField()
    {
        var cachedField = typeof(BrightIdeasSoftware.VirtualObjectListView).GetField(
            "virtualListSizeFieldInfo", BindingFlags.NonPublic | BindingFlags.Static);
        if (cachedField is null || cachedField.GetValue(null) is not null)
        {
            return;
        }

        var target = typeof(ListView).GetField("virtualListSize", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? typeof(ListView).GetField("_virtualListSize", BindingFlags.NonPublic | BindingFlags.Instance);

        if (target is not null)
        {
            cachedField.SetValue(null, target);
        }
    }
}
