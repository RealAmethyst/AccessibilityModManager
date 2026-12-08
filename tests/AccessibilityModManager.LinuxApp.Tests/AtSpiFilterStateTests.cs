using System.Reflection;
using AccessibilityModManager.Infrastructure.Services;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Xunit;

namespace AccessibilityModManager.LinuxApp.Tests;

/// <summary>
/// What the AT-SPI bridge reports for a filter entry: Orca reads a list item's tick from the
/// checkable and checked states, so both must come from the entry itself.
/// </summary>
public sealed class AtSpiFilterStateTests
{
    private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Checked = 4, Selectable = 22, Checkable = 41;

    [AvaloniaFact]
    public void Filter_entry_reports_checkable_and_follows_its_tick()
    {
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new FilterList("Tags", [new FilterOption("audio-cues", "Audio cues")], selected, () => { });
        var window = new Window { Content = list };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var node = CreateNode(ControlAutomationPeer.CreatePeerForElement((Control)list.ContainerFromIndex(0)!)!);
        try
        {
            Assert.Equal("list item", RoleName(node));
            var states = States(node);
            Assert.True(Has(states, Checkable));
            Assert.True(Has(states, Selectable));
            Assert.False(Has(states, Checked));
            list.Toggle((FilterListItem)list.ContainerFromIndex(0)!);
            Assert.True(Has(States(node), Checked));
            Assert.Contains("audio-cues", selected);
        }
        finally { Invoke(node, "Detach"); window.Close(); }
    }

    private static object CreateNode(AutomationPeer peer)
    {
        var assembly = Assembly.Load("Avalonia.FreeDesktop.AtSpi");
        var server = Activator.CreateInstance(assembly.GetType("Avalonia.FreeDesktop.AtSpi.AtSpiServer")!, true)!;
        var type = assembly.GetType("Avalonia.FreeDesktop.AtSpi.AtSpiNode")!;
        var node = type.GetMethod("Create", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [peer, server])!;
        Invoke(node, "Attach", [null]);
        return node;
    }

    private static string RoleName(object node)
    {
        var type = node.GetType();
        var peer = (AutomationPeer)type.GetProperty("Peer", InstanceMembers)!.GetValue(node)!;
        var role = type.GetMethod("ToAtSpiRole", BindingFlags.Static | BindingFlags.Public)!
            .Invoke(null, [peer.GetAutomationControlType(), peer]);
        return (string)type.GetMethod("ToAtSpiRoleName", BindingFlags.Static | BindingFlags.Public)!.Invoke(null, [role])!;
    }

    private static List<uint> States(object node) => (List<uint>)Invoke(node, "ComputeStates")!;
    private static bool Has(List<uint> states, int state) => (states[state / 32] & (1u << (state % 32))) != 0;
    private static object? Invoke(object target, string name, object?[]? args = null) =>
        target.GetType().GetMethod(name, InstanceMembers)!.Invoke(target, args);
}
