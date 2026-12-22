using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Forms = System.Windows.Forms;

// 仅由 CompatibilityChecks 在 PrivateRun 的无输入桌面运行。
static partial class CompatibilityChecks
{
    const string ListFamily = "Win32列表";
    const string ListClass = "LISTBOX";
    const int ListId = 104, ListCount = 18, IntendedIndex = 1;
    const int WsChild = 0x40000000, WsVisible = 0x10000000, WsVScroll = 0x00200000, WsBorder = 0x00800000, WsTabStop = 0x00010000;
    const int LbsNotify = 0x1, LbsMultipleSel = 0x8, LbsOwnerDrawFixed = 0x10, LbsOwnerDrawVariable = 0x20;
    const int LbsMultiColumn = 0x200, LbsWantKeyboardInput = 0x400, LbsExtendedSel = 0x800;
    const int LbsNoData = 0x2000, LbsNoSel = 0x4000, LbsComboBox = 0x8000;
    const int LbAddString = 0x0180, LbInsertString = 0x0181, LbDeleteString = 0x0182, LbResetContent = 0x0184;
    const int LbSetCurSel = 0x0186, LbGetCurSel = 0x0188, LbGetText = 0x0189, LbGetTextLen = 0x018a;
    const int LbGetCount = 0x018b, LbGetTopIndex = 0x018e, LbSetTopIndex = 0x0197, LbGetItemRect = 0x0198;
    const int LbGetCaretIndex = 0x019f, WmCommand = 0x0111, LbnSelChange = 1, WmKeyDown = 0x0100, VkDown = 0x28;
    const uint ListSendFlags = 0x23, ListTimeout = 400;
    const string InvalidList = "夹具列表身份或状态不符";

    static partial void RunDirectListMode(string[] args, ref int? exit)
    {
        if (args.Length != 1 || args[0] != "--direct-list")
            return;

        using (var sentinel = new Fixture("焦点"))
        using (var fixture = new Fixture(ListFamily))
        using (var sessions = new Sessions(fixture.Target))
        {
            var probe = new ListProbe(fixture);
            var log = new List<string[]>
            {
                new[] { "用例", "发送或动作结果", "选中索引", "父窗通知", "通知所见索引", "应用回执索引",
                    "索引写入次数", "目标激活增量", "目标焦点事件增量", "哨兵焦点保持", "鼠标消息增量", "判定" }
            };
            void Case(string name, Func<string> body, bool requireStableFocus = true)
            {
                Check(fixture.Ask("reset-list") == "ok", "无法重置列表夹具");
                var before = fixture.Read();
                var otherBefore = sentinel.Read();
                Check(before[Field.List] == 0 && otherBefore[Field.Focused] == 1, "缺少列表或焦点基线");
                string verdict = "通过", result = "";
                try
                {
                    result = body();
                }
                catch (Exception error)
                {
                    verdict = error is CheckFailure ? error.Message : "异常：" + error.GetType().Name;
                }
                var after = fixture.Read();
                var otherAfter = sentinel.Read();
                var receipt = probe.Receipt();
                int activations = after[Field.Activation] - before[Field.Activation];
                int focus = after[Field.Focus] - before[Field.Focus];
                int mouse = after[Field.Mouse] - before[Field.Mouse] + otherAfter[Field.Mouse] - otherBefore[Field.Mouse];
                bool sentinelStable = otherAfter[Field.Focused] == 1 && otherBefore[Field.Activation] == otherAfter[Field.Activation] &&
                    otherBefore[Field.Focus] == otherAfter[Field.Focus];
                if (mouse != 0 || requireStableFocus && (!sentinelStable || activations != 0 || focus != 0 ||
                    before[Field.Focused] != after[Field.Focused]))
                    verdict = "输入或焦点基线变化";
                if (verdict != "通过")
                {
                    failures++;
                    Console.WriteLine("{0}：{1}", name, verdict);
                }
                log.Add(new[] { name, result, Number(after[Field.List]), Number(receipt.Notifications),
                    Number(receipt.NotifiedIndex), Number(receipt.HandledIndex), Number(receipt.SetRequests),
                    Number(activations), Number(focus), sentinelStable ? "是" : "否", Number(mouse), verdict });
            }

            void CheckUnchanged()
            {
                var receipt = probe.Receipt();
                Check(fixture.Read()[Field.List] == 0 && receipt.Notifications == 0 && receipt.HandledIndex == -1 &&
                    receipt.SetRequests == 0, "拒绝后发现投递、通知或应用状态变化");
            }

            Case("设置索引", () =>
            {
                probe.Verify(Read(sessions.Strict));
                int answer = probe.Scalar(LbSetCurSel, IntendedIndex);
                Check(answer == IntendedIndex && fixture.Read()[Field.List] == IntendedIndex, "列表索引未写入");
                var receipt = probe.Receipt();
                Check(receipt.SetRequests == 1 && receipt.Notifications == 0 && receipt.HandledIndex == -1,
                    "设置索引的投递或通知回执不符");
                Check(Selected(Read(sessions.Strict), B), "UIA 未读回已选中");
                return "索引和 UIA 已选一致，应用未收到选择通知";
            });

            foreach (bool ignore in new[] { false, true })
                Case(ignore ? "补发通知，应用忽略" : "补发通知，应用处理", () =>
                {
                    probe.Verify(Read(sessions.Strict));
                    if (ignore)
                        Check(fixture.Ask("ignore-list-notification") == "ok", "无法设置应用处理分支");
                    Check(probe.Scalar(LbSetCurSel, IntendedIndex) == IntendedIndex, "列表索引未写入");
                    int answer = probe.SendSyntheticNotification();
                    Check(answer == 0 && fixture.Read()[Field.List] == IntendedIndex && Selected(Read(sessions.Strict), B),
                        "通知发送或选择回读不符");
                    var receipt = probe.Receipt();
                    Check(receipt.Notifications == 1 && receipt.NotifiedIndex == IntendedIndex &&
                        receipt.HandledIndex == (ignore ? -1 : IntendedIndex), "通知和应用回执不符");
                    return "父窗返回 0，LB_GETCURSEL 和 UIA 均读回目标";
                });

            foreach (bool ignore in new[] { false, true })
                Case(ignore ? "定向向下键消息，应用忽略" : "定向向下键消息，应用处理", () =>
                {
                    probe.Verify(Read(sessions.Strict));
                    Check(probe.Scalar(LbGetCaretIndex) == 0, "键消息试验的插入符位置不符");
                    if (ignore)
                        Check(fixture.Ask("ignore-list-notification") == "ok", "无法设置应用处理分支");
                    int answer = probe.Scalar(WmKeyDown, VkDown, 0x01500001);
                    var receipt = probe.Receipt();
                    Check(fixture.Read()[Field.List] == IntendedIndex && receipt.Notifications == 1 &&
                        receipt.NotifiedIndex == IntendedIndex && receipt.SetRequests == 0 &&
                        receipt.HandledIndex == (ignore ? -1 : IntendedIndex), "原生键消息的选择或通知不符");
                    return "控件返回 " + Number(answer) + "，控件产生真实选择通知";
                });

            Case("定向键消息触发应用聚焦", () =>
            {
                probe.Verify(Read(sessions.Strict));
                var before = fixture.Read();
                Check(fixture.Ask("focus-on-list-notification") == "ok", "无法启用焦点变化夹具");
                probe.Scalar(WmKeyDown, VkDown, 0x01500001);
                Check(fixture.Read()[Field.Focus] > before[Field.Focus] && probe.Receipt().HandledIndex == IntendedIndex,
                    "未观测到应用处理真实通知后改变目标线程焦点");
                return "父窗处理真实选择通知时聚焦列表";
            }, requireStableFocus: false);

            Case("索引写入超时", () =>
            {
                probe.Verify(Read(sessions.Strict));
                Check(fixture.Ask("delay-list") == "ok", "无法启用延迟投递夹具");
                bool sent = probe.TryScalar(LbSetCurSel, IntendedIndex, 0, 70, out _);
                Check(!sent, "延迟写入没有超时");
                Check(fixture.Read()[Field.List] == IntendedIndex && probe.Receipt().SetRequests == 1,
                    "超时后的迟到写入或单次投递未被证实");
                return "发送超时，随后第一次写入生效";
            });

            foreach (bool useKey in new[] { false, true })
                Case(useKey ? "最后校验后插入一项，再处理键消息" : "最后校验后插入一项，再处理索引写入", () =>
                {
                    probe.Verify(Read(sessions.Strict));
                    Check(fixture.Ask("insert-at-list-dispatch") == "ok", "无法启用重排夹具");
                    probe.Scalar(useKey ? WmKeyDown : LbSetCurSel, useKey ? VkDown : IntendedIndex, useKey ? 0x01500001 : 0);
                    int selected = probe.Scalar(LbGetCurSel);
                    var receipt = probe.Receipt();
                    Check(selected == IntendedIndex && probe.Text(selected) != B &&
                        receipt.Notifications == (useKey ? 1 : 0) && receipt.HandledIndex == (useKey ? selected : -1),
                        "未复现索引一致时的错项选择或通知");
                    return useKey ? "应用已处理错项的真实通知" : "索引回读一致，实际已选文本不同";
                });

            foreach (var scenario in new[] { "offscreen-duplicate", "scroll-list", "disable-list", "hide-list" })
                Case(scenario == "offscreen-duplicate" ? "可视范围外同名" :
                    scenario == "scroll-list" ? "目标项已滚出" : scenario == "disable-list" ? "列表禁用" : "列表隐藏", () =>
                {
                    Check(fixture.Ask(scenario) == "ok", "无法设置拒绝条件");
                    string reason = scenario == "offscreen-duplicate" ? "列表文本并非唯一" :
                        scenario == "disable-list" ? InvalidList : "UIA 未提供可用可见列表项";
                    Expect(() => probe.Verify(Read(sessions.Strict)), reason);
                    CheckUnchanged();
                    return reason;
                });

            Case("后台模式", () =>
            {
                var frame = Read(sessions.Strict);
                var step = ListStep(frame);
                Check(!Desktop.Direct(frame.View, step), "原生列表被标记为定向");
                int approvals = 0;
                Expect(() => sessions.Strict.Act(frame, step, null, false, _ =>
                {
                    approvals++;
                    return Task.FromResult(true);
                }, None).GetAwaiter().GetResult(), "已按仅后台要求暂停");
                Check(approvals == 0, "后台拒绝进入了确认");
                CheckUnchanged();
                return "确认前拒绝";
            });

            Case("缺少动作确认", () =>
            {
                var frame = Read(sessions.Compatible);
                Expect(() => sessions.Compatible.Act(frame, ListStep(frame), null, false, null, None)
                    .GetAwaiter().GetResult(), "需要逐步确认");
                CheckUnchanged();
                return "缺少逐步确认，投递前拒绝";
            });

            Case("自动模式前台提示及拒绝确认", () =>
            {
                var automatic = new Session(fixture.Target, false, false, false, false, mode: InputPolicy.Automatic);
                try
                {
                    var frame = Read(automatic);
                    var step = ListStep(frame);
                    int approvals = 0;
                    Expect(() => automatic.Act(frame, step, null, false, review =>
                    {
                        approvals++;
                        Check(review.Snapshot == frame && review.Control.id == step.id &&
                            review.Title.Contains("前台") && review.Warning.Contains("松开键鼠"), "缺少前台确认文案或动作绑定");
                        return Task.FromResult(false);
                    }, None).GetAwaiter().GetResult(), "拒绝确认");
                    Check(approvals == 1, "确认次数不符");
                    CheckUnchanged();
                    return "提示人工切换并请求确认，拒绝后未投递";
                }
                finally { automatic.End(); }
            });

            Case("兼容模式依既有 UIA 路线回读", () =>
            {
                var frame = Read(sessions.Compatible);
                var step = ListStep(frame);
                int approvals = 0;
                var returned = sessions.Compatible.Act(frame, step, null, false, review =>
                {
                    approvals++;
                    Check(review.Snapshot == frame && review.Control.id == step.id &&
                        review.Warning.Contains("前台"), "缺少辅助功能警示或动作绑定");
                    return Task.FromResult(true);
                }, None).GetAwaiter().GetResult();
                Check(approvals == 1 && returned == sessions.Compatible.Last && returned.View.token != frame.View.token &&
                    Selected(returned, B) && fixture.Read()[Field.List] == IntendedIndex, "UIA 选择和独立回读不符");
                return "返回新观察，UIA 和控件状态已选";
            }, requireStableFocus: false);

            foreach (var scenario in new[] { "stale", "rename-list", "revoke", "password" })
                Case(scenario == "stale" ? "旧观察" : scenario == "rename-list" ? "确认中列表项被替换" :
                    scenario == "revoke" ? "确认中撤销" : "确认中出现密码框", () =>
                {
                    var session = new Session(fixture.Target, false, false, false, false);
                    try
                    {
                        var frame = Read(session);
                        var step = ListStep(frame);
                        if (scenario == "stale")
                            Read(session);
                        int approvals = 0;
                        string reason = scenario == "stale" ? "观察失效" : scenario == "rename-list" ? "界面有变动，已取消本步" :
                            scenario == "revoke" ? "取消" : "密码保护";
                        Expect(() => session.Act(frame, step, null, false, _ =>
                        {
                            approvals++;
                            if (scenario == "revoke")
                                session.End();
                            else
                                Check(fixture.Ask(scenario) == "ok", "无法修改确认中的夹具状态");
                            return Task.FromResult(true);
                        }, None).GetAwaiter().GetResult(), reason);
                        Check(approvals == (scenario == "stale" ? 0 : 1) && session.StopWarning == null,
                            "发送前拒绝错误地进入确认或标记为已尝试投递");
                        CheckUnchanged();
                        return "投递前拒绝";
                    }
                    finally { session.End(); }
                });

            File.WriteAllLines(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "direct-list.csv"),
                log.Select(row => string.Join(",", row.Select(Csv))), new UTF8Encoding(true));
            Console.WriteLine("原生列表隔离试验共 {0} 行，{1} 行未通过。", log.Count - 1, failures);
            exit = failures == 0 ? 0 : 1;
        }
    }

    static Item ListItem(Frame frame) => frame.View.items.SingleOrDefault(item => item.kind == "ListItem" && item.name == B);
    static Step ListStep(Frame frame)
    {
        var item = ListItem(frame);
        Check(item != null && item.op == "select" && !item.direct, "列表项的 UIA 选择动作或路径不符");
        return Desktop.Parse(frame.View, "选择 「" + B + "」");
    }

    static bool Selected(Frame frame, string name) =>
        frame.View.items.Any(item => item.kind == "ListItem" && item.op == "select" && item.name == name + " [已选]");

    sealed class ListProbe
    {
        readonly Fixture fixture;
        readonly IntPtr list;
        readonly uint thread;

        internal ListProbe(Fixture fixture)
        {
            RequirePrivateDesktop();
            Check(fixture.Family == ListFamily, "列表探针仅接收专用夹具");
            this.fixture = fixture;
            list = new IntPtr(long.Parse(fixture.Ask("list-handle"), Invariant));
            thread = Native.GetWindowThreadProcessId(fixture.Target.H, out _);
            CheckIdentity();
        }

        void CheckIdentity()
        {
            RequirePrivateDesktop();
            var target = fixture.Target;
            target.Check();
            var name = new StringBuilder(32);
            Check(thread != 0 && list != target.H && Native.GetWindowThreadProcessId(list, out int owner) == thread &&
                owner == target.Pid && Native.GetAncestor(list, 1) == target.H &&
                GetDlgCtrlID(list) == ListId && GetDlgItem(target.H, ListId) == list &&
                GetClassName(list, name, name.Capacity) > 0 && name.ToString().Equals(ListClass, StringComparison.OrdinalIgnoreCase) &&
                IsWindowUnicode(list), InvalidList);
        }

        internal void Verify(Frame frame)
        {
            CheckIdentity();
            int style = GetWindowLong(list, -16);
            const int required = WsChild | LbsNotify;
            const int disallowed = LbsMultipleSel | LbsOwnerDrawFixed | LbsOwnerDrawVariable | LbsMultiColumn |
                LbsWantKeyboardInput | LbsExtendedSel | LbsNoData | LbsNoSel | LbsComboBox;
            if ((style & required) != required || (style & disallowed) != 0 ||
                !IsWindowEnabled(fixture.Target.H) || !IsWindowEnabled(list))
                throw new Exception(InvalidList);
            var item = ListItem(frame);
            if (item == null || item.op != "select" || item.bounds.IsEmpty || !Native.IsWindowVisible(list))
                throw new Exception("UIA 未提供可用可见列表项");
            Check(!frame.View.classic && !frame.View.truncated && frame.View.target == fixture.Target, InvalidList);
            var details = ((SelectionItemPattern)item.node.GetCurrentPattern(SelectionItemPattern.Pattern)).Current;
            var container = details.SelectionContainer;
            Check(container != null, "UIA 选择项缺少选择容器");
            var anchor = AutomationElement.FromHandle(list);
            var parent = TreeWalker.RawViewWalker.GetParent(item.node);
            // SelectionContainer 可返回没有 HWND 属性的提供者节点。同一运行时身份须与 HWND 锚点相符。
            var containerHandle = new IntPtr(container.Current.NativeWindowHandle);
            Check((containerHandle == IntPtr.Zero || containerHandle == list) && parent != null &&
                new IntPtr(parent.Current.NativeWindowHandle) == list && parent.Current.ProcessId == fixture.Target.Pid &&
                parent.Current.ControlType == ControlType.List && Automation.Compare(parent, container) &&
                Automation.Compare(parent, anchor), "UIA 选择容器、父节点或 HWND 不一致");
            Check(!((SelectionPattern)parent.GetCurrentPattern(SelectionPattern.Pattern)).Current.CanSelectMultiple, "UIA 容器支持多选");
            Check(item.node.Current.IsEnabled && !item.node.Current.IsOffscreen && !details.IsSelected &&
                item.node.Current.Name == B && Scalar(LbGetCurSel) == 0, "UIA 项目或原生选择状态不符");

            int count = Scalar(LbGetCount);
            Check(count > IntendedIndex && count <= ListCount + 1, "原生列表项目计数不符");
            var matches = Enumerable.Range(0, count).Where(index => Text(index) == B).ToArray();
            if (matches.Length != 1)
                throw new Exception("列表文本并非唯一");
            Check(matches[0] == IntendedIndex && Scalar(LbGetTopIndex) <= IntendedIndex, "列表索引或滚动位置不符");
            var rectSent = SendListRect(list, LbGetItemRect, new IntPtr(IntendedIndex), out var row, ListSendFlags, ListTimeout,
                out IntPtr answer);
            Check(rectSent != IntPtr.Zero && answer.ToInt64() != -1, "原生列表矩形读取失败");
            Check(GetClientRect(list, out var client) && row.Left >= client.Left && row.Right <= client.Right &&
                row.Top >= client.Top && row.Bottom <= client.Bottom && row.Top < row.Bottom, "列表项超出客户区");
            var origin = new ClientPoint();
            Check(ClientToScreen(list, ref origin) && Math.Abs(item.bounds.Top - (origin.Y + row.Top)) <= 2 &&
                Math.Abs(item.bounds.Bottom - (origin.Y + row.Bottom)) <= 2, "列表项矩形与 UIA 不匹配");
        }

        internal string Text(int index)
        {
            int length = Scalar(LbGetTextLen, index);
            Check(length > 0 && length < 64, "原生列表项目文本长度不符");
            var text = new StringBuilder(64);
            Check(SendListText(list, LbGetText, new IntPtr(index), text, ListSendFlags, ListTimeout, out var answer) != IntPtr.Zero &&
                answer.ToInt64() == length && text.Length == length, "列表项文本消息未按预期跨进程返回");
            return text.ToString();
        }

        internal bool TryScalar(int message, int wParam, int lParam, uint timeout, out IntPtr answer)
        {
            CheckIdentity();
            return SendListMessage(list, message, new IntPtr(wParam), new IntPtr(lParam), ListSendFlags, timeout, out answer) != IntPtr.Zero;
        }

        internal int Scalar(int message, int wParam = 0, int lParam = 0)
        {
            Check(TryScalar(message, wParam, lParam, ListTimeout, out var answer), "夹具窗口消息未按时返回");
            return answer.ToInt32();
        }

        internal int SendSyntheticNotification()
        {
            CheckIdentity();
            Check(SendListMessage(fixture.Target.H, WmCommand, new IntPtr((LbnSelChange << 16) | ListId), list, ListSendFlags,
                ListTimeout, out var answer) != IntPtr.Zero, "夹具父窗未按时返回");
            return answer.ToInt32();
        }

        internal ListReceipt Receipt() => new ListReceipt(fixture.Ask("list-receipt"));
    }

    sealed class ListReceipt
    {
        internal readonly int Notifications, NotifiedIndex, HandledIndex, SetRequests;
        internal ListReceipt(string text)
        {
            var values = text.Split(' ').Select(value => int.Parse(value, Invariant)).ToArray();
            Check(values.Length == 4, "列表夹具回执长度无效");
            Notifications = values[0];
            NotifiedIndex = values[1];
            HandledIndex = values[2];
            SetRequests = values[3];
        }
    }

    sealed class ListEvents : Forms.NativeWindow
    {
        internal int Notifications, NotifiedIndex, HandledIndex, SetRequests;
        internal bool Ignore, FocusOnNotification, DelayNext, InsertNext;
        readonly IntPtr list;
        readonly bool host;
        internal ListEvents(IntPtr window, IntPtr list, bool host)
        {
            this.list = list;
            this.host = host;
            AssignHandle(window);
        }

        protected override void WndProc(ref Forms.Message message)
        {
            if (host && message.Msg == WmCommand && message.LParam == list &&
                message.WParam.ToInt64() == ((LbnSelChange << 16) | ListId))
            {
                Notifications++;
                NotifiedIndex = Send(list, LbGetCurSel, IntPtr.Zero, IntPtr.Zero).ToInt32();
                if (!Ignore)
                    HandledIndex = NotifiedIndex;
                if (FocusOnNotification)
                    SetFocus(list);
                message.Result = IntPtr.Zero;
                return;
            }
            if (!host && message.Msg == LbSetCurSel)
            {
                SetRequests++;
                if (DelayNext)
                {
                    DelayNext = false;
                    Thread.Sleep(300);
                }
            }
            if (!host && InsertNext && (message.Msg == LbSetCurSel || message.Msg == WmKeyDown))
            {
                InsertNext = false;
                SendText(list, LbInsertString, new IntPtr(IntendedIndex), "新增夹具项");
            }
            base.WndProc(ref message);
        }
    }

    static partial void MakeDirectListFixture(FixtureView view, string family, ref bool handled)
    {
        if (family != ListFamily)
            return;
        handled = true;
        var module = GetModuleHandle(null);
        var windowClass = new WindowClass
        {
            Procedure = NativeHostProcedure,
            Module = module,
            Brush = new IntPtr(6),
            Name = "RCEasyControlListChecks"
        };
        Check(RegisterClass(ref windowClass) != 0, "无法注册原生列表夹具");
        var host = CreateWindowEx(0, windowClass.Name, Title, 0x02cf0000, 230, 80, 360, 250,
            IntPtr.Zero, IntPtr.Zero, module, IntPtr.Zero);
        Check(host != IntPtr.Zero, "无法创建列表夹具窗口");
        var list = CreateWindowEx(0, ListClass, "", WsChild | WsVisible | WsVScroll | WsBorder | WsTabStop | LbsNotify,
            12, 12, 240, 114, host, new IntPtr(ListId), module, IntPtr.Zero);
        Check(list != IntPtr.Zero, "无法创建原生列表");
        view.Handle = host;
        var parentEvents = new ListEvents(host, list, true);
        var listEvents = new ListEvents(list, list, false);
        view.Monitor(host, list);
        Native.ShowWindow(host, 4);
        view.ReadState = Enumerable.Repeat<Func<int>>(() => 0, (int)Field.Activation).ToArray();
        view.ReadState[(int)Field.List] = () => Send(list, LbGetCurSel, IntPtr.Zero, IntPtr.Zero).ToInt32();
        view.ShowPassword = () => Check(CreateWindowEx(0, "EDIT", "fixture-dummy", 0x50810020, 12, 140, 220, 28,
            host, new IntPtr(ListId + 1), module, IntPtr.Zero) != IntPtr.Zero, "无法创建密码夹具");
        view.ListCommand = command =>
        {
            switch (command)
            {
                case "list-handle":
                    return Number(list.ToInt64());
                case "list-receipt":
                    return string.Join(" ", new[] { parentEvents.Notifications, parentEvents.NotifiedIndex,
                        parentEvents.HandledIndex, listEvents.SetRequests }.Select(value => Number(value)));
                case "reset-list":
                    SetFocus(IntPtr.Zero);
                    SetActiveWindow(IntPtr.Zero);
                    EnableWindow(list, true);
                    Native.ShowWindow(list, 4);
                    Send(list, LbResetContent, IntPtr.Zero, IntPtr.Zero);
                    for (int index = 0; index < ListCount; index++)
                        SendText(list, LbAddString, IntPtr.Zero, index == 0 ? A : index == IntendedIndex ? B : "夹具备选 " + Number(index));
                    Send(list, LbSetCurSel, IntPtr.Zero, IntPtr.Zero);
                    Send(list, LbSetTopIndex, IntPtr.Zero, IntPtr.Zero);
                    listEvents.SetRequests = parentEvents.Notifications = 0;
                    parentEvents.NotifiedIndex = parentEvents.HandledIndex = -1;
                    parentEvents.Ignore = parentEvents.FocusOnNotification = listEvents.DelayNext = listEvents.InsertNext = false;
                    break;
                case "ignore-list-notification":
                    parentEvents.Ignore = true;
                    break;
                case "focus-on-list-notification":
                    parentEvents.FocusOnNotification = true;
                    break;
                case "delay-list":
                    listEvents.DelayNext = true;
                    break;
                case "insert-at-list-dispatch":
                    listEvents.InsertNext = true;
                    break;
                case "offscreen-duplicate":
                    SendText(list, LbAddString, IntPtr.Zero, B);
                    break;
                case "scroll-list":
                    Send(list, LbSetTopIndex, new IntPtr(10), IntPtr.Zero);
                    break;
                case "disable-list":
                    EnableWindow(list, false);
                    break;
                case "hide-list":
                    Native.ShowWindow(list, 0);
                    break;
                case "rename-list":
                    Send(list, LbDeleteString, new IntPtr(IntendedIndex), IntPtr.Zero);
                    SendText(list, LbInsertString, new IntPtr(IntendedIndex), "替换夹具项");
                    break;
                default:
                    throw new CheckFailure("未知的列表夹具指令");
            }
            return "ok";
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ClientRect
    {
        internal int Left, Top, Right, Bottom;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ClientPoint
    {
        internal int X, Y;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr hwnd, StringBuilder name, int capacity);
    [DllImport("user32.dll")] static extern int GetDlgCtrlID(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr GetDlgItem(IntPtr parent, int id);
    [DllImport("user32.dll")] static extern bool IsWindowUnicode(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool EnableWindow(IntPtr hwnd, bool enable);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hwnd, out ClientRect rect);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hwnd, ref ClientPoint point);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    static extern IntPtr SendListMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
    static extern IntPtr SendListText(IntPtr hwnd, int message, IntPtr wParam, [Out] StringBuilder text, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    static extern IntPtr SendListRect(IntPtr hwnd, int message, IntPtr wParam, out ClientRect rect, uint flags, uint timeout, out IntPtr result);
}
