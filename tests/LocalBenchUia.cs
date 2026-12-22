using System;
using System.Runtime.InteropServices;

static partial class LocalBench
{
    sealed class UiaClient : IDisposable
    {
        readonly IUIAutomation2 client;

        internal UiaClient()
        {
            var type = Type.GetTypeFromCLSID(new Guid("e22ad333-b25f-460c-83d0-0581107395c9"), true); // CUIAutomation8
            client = (IUIAutomation2)Activator.CreateInstance(type);
            try
            {
                client.SetAutoSetFocus(false);
                client.SetConnectionTimeout(1200);
                client.SetTransactionTimeout(1200);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal UiaControls Open(FixtureProcess fixture) => new UiaControls(client, fixture);
        public void Dispose() => Marshal.ReleaseComObject(client);
    }

    sealed class UiaControls : IDisposable
    {
        const int ProcessIdProperty = 30002, NameProperty = 30005, ValuePatternId = 10002;
        readonly IUIAutomationElement edit, label;
        readonly IUIAutomationValuePattern value;

        internal UiaControls(IUIAutomation2 client, FixtureProcess fixture)
        {
            try
            {
                edit = client.ElementFromHandle(fixture.Edit);
                label = client.ElementFromHandle(fixture.Label);
                Require((int)edit.GetCurrentPropertyValue(ProcessIdProperty) == fixture.Target.Pid &&
                    (int)label.GetCurrentPropertyValue(ProcessIdProperty) == fixture.Target.Pid, "UIA 元素进程与夹具不符。");
                value = (IUIAutomationValuePattern)edit.GetCurrentPattern(ValuePatternId);
                Require(value != null, "夹具输入框未提供 UIA 值模式。");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void Write(string input) => value.SetValue(input);
        internal string Read() => (string)label.GetCurrentPropertyValue(NameProperty);

        public void Dispose()
        {
            if (value != null)
                Marshal.ReleaseComObject(value);
            if (label != null)
                Marshal.ReleaseComObject(label);
            if (edit != null)
                Marshal.ReleaseComObject(edit);
        }
    }

    // UIAutomationClient.h declares the preceding COM slots. The CLR reserves
    // _VtblGap slots so this test only declares the members it uses.
    [ComImport, Guid("34723aff-0c9d-49d0-9896-7ab52df8cd8a"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomation2
    {
        void _VtblGap1_3();
        IUIAutomationElement ElementFromHandle(IntPtr window);
        void _VtblGap2_52();
        void SetAutoSetFocus([MarshalAs(UnmanagedType.Bool)] bool enabled);
        void _VtblGap3_1();
        void SetConnectionTimeout(uint milliseconds);
        void _VtblGap4_1();
        void SetTransactionTimeout(uint milliseconds);
    }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationElement
    {
        void _VtblGap1_7();
        [return: MarshalAs(UnmanagedType.Struct)] object GetCurrentPropertyValue(int property);
        void _VtblGap2_5();
        [return: MarshalAs(UnmanagedType.IUnknown)] object GetCurrentPattern(int pattern);
    }

    [ComImport, Guid("a94cd8b1-0844-4cd6-9d2d-640537ab39e9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationValuePattern
    {
        void SetValue([MarshalAs(UnmanagedType.BStr)] string value);
    }
}
