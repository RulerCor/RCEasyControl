using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

static class ExpansionPanelChecks
{
    [STAThread]
    static int Main()
    {
        const string prefix = "RCEasyControl-RangeChecks-";
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        var name = new StringBuilder(128);
        Desktop.Require(GetName(desktop, 2, name, name.Capacity * sizeof(char), out _) &&
            name.ToString().StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.ToString().Substring(prefix.Length), "N", out _) &&
            GetFlag(desktop, 6, out int receivesInput, sizeof(int), out _) && receivesInput == 0,
            "必须通过 PrivateRun 在不接收真实输入的隔离桌面运行。");
        ContextMenu shown = null;
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent,
            new RoutedEventHandler((sender, _) => shown = (ContextMenu)sender));
        var panel = new PanelUI(false, new LocalStore(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fixture-panel-store")),
            deferEnumeration: true);
        panel.W.ShowActivated = false;
        panel.W.ShowInTaskbar = false;
        try
        {
            panel.W.Show();
            panel.CheckExpansionInsertion(() => shown);
            Console.WriteLine("面板展开与收起插入通过，保留树节点主动作。");
            return 0;
        }
        finally { panel.W.Close(); }
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW")]
    static extern bool GetFlag(IntPtr desk, int index, out int value, int bytes, out int needed);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode)]
    static extern bool GetName(IntPtr desk, int index, StringBuilder name, int bytes, out int needed);
}

sealed partial class PanelUI
{
    internal void CheckExpansionInsertion(Func<ContextMenu> opened)
    {
        var combo = new Item { id = 1, name = "夹具组合框", kind = "ComboBox", op = "", expansion = ExpandCollapseState.Collapsed };
        var branch = new Item { id = 2, name = "夹具树节点", kind = "TreeItem", op = "select", expansion = ExpandCollapseState.Expanded };
        var view = new View { items = { combo, branch } };
        Present(new Frame { View = view });

        void Choose(int row, int expectedOptions, string verb, string expectedOperation, int id)
        {
            list.SelectedIndex = row;
            B("AddAction").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            W.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var menu = opened();
            Desktop.Require(menu?.IsOpen == true && menu.Items.Count == expectedOptions, "插入菜单的可用动作不符。");
            foreach (MenuItem item in menu.Items)
                if (Equals(item.Header, verb))
                    item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            var action = Desktop.Parse(view, Instruction.Compile(input.Text).Last().source);
            Desktop.Require(action.op == expectedOperation && action.id == id, "插入的指令或控件不符。");
        }

        Choose(0, 2, "展开", "expand", combo.id);
        Choose(1, 3, "收起", "collapse", branch.id);
        Choose(1, 3, "选择", "select", branch.id);
    }
}
