using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

// 一次听写只为选定目标读取控件。预查结果可用于这次听写的手动草稿候选。
sealed partial class PanelUI
{
    sealed class SpeechPreview : IDisposable
    {
        readonly IntentLead lead = new IntentLead();
        readonly Stopwatch elapsed = Stopwatch.StartNew();
        readonly DispatcherTimer timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(40) };
        readonly PanelUI panel;
        readonly Target target;
        readonly long revision;
        readonly Func<bool> listening;
        readonly Action<string> show;
        readonly CancellationTokenSource reading;
        readonly CancellationToken cancel;
        readonly CancellationTokenRegistration cancellation;
        readonly SpeechAim aim;
        readonly bool continuous;
        Task<View> observation;
        Func<bool> latest;
        string words;
        long heardAt;
        bool mayAim;
        bool closed, showing;
        public SpeechPreview(PanelUI panel, Func<bool> listening, Action<string> show, CancellationToken cancel = default)
        {
            this.panel = panel;
            target = panel.picker.SelectedItem as Target;
            revision = panel.revision;
            this.listening = listening;
            this.show = show;
            timer.Tick += Tick;
            this.cancel = cancel;
            continuous = panel.flow != null;
            aim = Allowed() ? SpeechAim.Create(panel, target) : null;
            reading = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            cancellation = cancel.Register(OnCancelled);
            if (Allowed() && aim == null)
                _ = Read();
        }
        public void Feed(string partial, Func<bool> isLatest) => Feed(partial, isLatest, !continuous);

        // 连续听写需要保留分句动作，撤回后的末句可能是以前的语音。
        public void Feed(VoiceFlowDraft draft, Func<bool> isLatest) =>
            Feed(draft.Command == VoiceFlowCommand.None ? draft.Segments.LastOrDefault() : null, isLatest, true);

        void Feed(string partial, Func<bool> isLatest, bool allowAim)
        {
            if (!isLatest())
                return;
            Withdraw();
            if (!Current())
                return;
            latest = isLatest;
            words = partial;
            mayAim = allowAim;
            heardAt = elapsed.ElapsedMilliseconds;
            Apply(lead.Observe(partial, heardAt));
            timer.Start();
        }
        void Tick(object sender, EventArgs e)
        {
            if (!HasCurrentWords())
            {
                timer.Stop();
                Withdraw();
                return;
            }
            bool hadOutline = aim?.Visible == true;
            aim?.Check();
            if (hadOutline && !aim.Visible && continuous)
                Withdraw();
            Apply(lead.Tick(elapsed.ElapsedMilliseconds));
        }
        bool HasCurrentWords() => Current() && latest != null && latest() &&
            elapsed.ElapsedMilliseconds - heardAt < IntentLead.FreshnessMs;
        bool Allowed() => !closed && panel.revision == revision && target != null && panel.picker.SelectedItem == target &&
            !cancel.IsCancellationRequested && panel.prefs.VoicePreview && panel.SpeechPolicy();
        bool Current() => Allowed() && listening();
        void Show(string text)
        {
            showing = true;
            show(text);
        }
        void Withdraw()
        {
            aim?.Clear();
            if (!showing)
                return;
            showing = false;
            show("");
        }
        void Apply(IntentLead.Change change)
        {
            if (change.Kind == IntentLead.EventKind.None)
                return;
            if (change.Kind == IntentLead.EventKind.Withdraw)
            {
                Withdraw();
                return;
            }
            if (!HasCurrentWords())
                return;
            string operation = mayAim && aim != null ? SpeechAim.LiteralOperation(change, words) : null;
            _ = Find(change, latest, operation);
        }

        Task<View> Read(bool validateAim = false)
        {
            if (observation == null || validateAim && observation.IsCompleted)
            {
                var token = reading.Token;
                observation = Task.Run(() => Observe(target, token, aim != null));
            }
            return observation;
        }

        static View Observe(Target target, CancellationToken cancel, bool bounds)
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                limit.CancelAfter(TimeSpan.FromMilliseconds(800));
                var view = Desktop.ReadView(target, false, limit.Token, bounds);
                return limit.IsCancellationRequested || view.truncated ? null : view;
            }
            catch (Exception) { return null; }
        }

        internal async Task<View> ForFinal()
        {
            Withdraw();
            if (!Allowed())
                return null;
            var view = await Read();
            return Allowed() ? view : null;
        }

        async Task Find(IntentLead.Change change, Func<bool> isLatest, string operation)
        {
            var view = await Read(operation != null);
            bool Valid() => HasCurrentWords() && isLatest() && lead.IsCurrent(change.Id);
            if (view == null || !Valid())
                return;
            if (operation != null)
            {
                aim.Present(view, change.Label, operation, Valid);
                if (continuous && aim.Visible && Valid())
                    Show("候选    " + change.Label + "   ·   尚未操作");
                return;
            }
            if (change.Request == IntentLead.RequestKind.ReadControls)
                Show("只读预查    " + view.items.Count + " 个控件");
            else
            {
                var matches = view.items.Where(item => string.Equals(item.name?.Trim(), change.Label, StringComparison.OrdinalIgnoreCase));
                // WPF 控件可同时公开控件和同名的内容文本。
                var actionable = matches.Where(item => change.Request == IntentLead.RequestKind.WarmUp
                    ? item.op == "set" : !string.IsNullOrEmpty(item.op)).Take(2).ToArray();
                var hits = actionable.Length == 0 && change.Request != IntentLead.RequestKind.WarmUp
                    ? matches.Take(2).ToArray() : actionable;
                if (hits.Length > 1)
                    Show("有重名控件，请核对屏幕上的名称。");
                else if (hits.Length == 1)
                    Show("候选    #" + hits[0].id + "  " + change.Label + "   ·   尚未操作");
            }
        }
        void OnCancelled()
        {
            if (panel.W.Dispatcher.CheckAccess())
                Withdraw();
            else if (!panel.W.Dispatcher.HasShutdownStarted)
                panel.W.Dispatcher.BeginInvoke((Action)Withdraw, DispatcherPriority.Send);
        }
        public void Dispose()
        {
            if (closed)
                return;
            closed = true;
            timer.Stop();
            timer.Tick -= Tick;
            lead.End();
            cancellation.Dispose();
            reading.Cancel();
            reading.Dispose();
            Withdraw();
        }
    }
}
