using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

sealed partial class PanelUI
{
    void OpenProxyChoices()
    {
        if (room != null || liveCancel != null || flow != null || selecting) return;
        var rows = new List<KeyValuePair<string, CheckBox>>();
        if (!BeginPreferenceChoices("系统代理", updated =>
        {
            foreach (var row in rows)
                updated.SetSystemProxy(row.Key, row.Value.IsChecked == true);
            updated.TrimProxyProviders();
        }, onSaved: updated => ApplyRouteChanges(prefs, updated), afterClose: UpdateModelFace))
            return;

        Body.Children.Add(PreferenceText("勾选的服务商跟随 Windows 系统代理，其余服务商直连。"));
        var scope = PreferenceText("同一服务商的新旧模型沿用此设置，并遵循 Windows 的代理例外。"
            + " 保存后，受影响的并行任务需要重新发送。", 14);
        scope.Margin = new Thickness(0, 5, 0, 2);
        Body.Children.Add(scope);
        var providers = new StackPanel();
        Body.Children.Add(PreferenceGroup(providers));
        var shown = new HashSet<string>();
        string current = ModelCatalog.ProxyKey(prefs.Url);
        void Add(string address, string name, string id)
        {
            string key = ModelCatalog.ProxyKey(address);
            if (key.Length == 0 || !shown.Add(key)) return;
            var label = new StackPanel();
            label.Children.Add(PreferenceText(name, 16, true));
            bool currentProvider = key == current;
            if (currentProvider) label.Children.Add(PreferenceText("本窗口的模型服务商", 14));
            var check = new CheckBox { Content = label, MinHeight = 48, IsChecked = prefs.UsesSystemProxy(address) };
            AutomationProperties.SetAutomationId(check, id);
            AutomationProperties.SetName(check, currentProvider ? name + UiText.Text("，本窗口的模型服务商") : name);
            providers.Children.Add(check);
            rows.Add(new KeyValuePair<string, CheckBox>(address, check));
        }
        foreach (var provider in ModelCatalog.All)
            if (provider.Id != "custom") Add(provider.Endpoint, provider.Name, "Proxy_" + provider.Id);

        int number = 0;
        foreach (var address in new[] { prefs.Url }.Concat(prefs.Choices().Select(item => item.Url)))
        {
            if (string.IsNullOrWhiteSpace(address) || prefs.ContainsSavedKey(address) ||
                ModelCatalog.Identify(address).Id != "custom") continue;
            try
            {
                var endpoint = Planner.Endpoint(new ModelOptions { Url = address });
                string title = ModelCatalog.ServiceBase(endpoint);
                if (!prefs.ContainsSavedKey(Uri.UnescapeDataString(title)))
                    Add(address, title, "Proxy_custom" + number++);
            }
            catch (InvalidOperationException) { }
        }
    }

    // The selection belongs to a provider, not to the model active in a panel.
    // Keep each task's model, temporary key and unrelated requests intact.
    void ApplyRouteChanges(Preferences before, Preferences after)
    {
        var changed = new HashSet<string>(before.ProxyProviders);
        changed.SymmetricExceptWith(after.ProxyProviders);
        if (changed.Count == 0) return;
        if (before.UsesSystemProxy(before.Url) != after.UsesSystemProxy(before.Url))
            ResetModelContext();
        foreach (var panel in desks.ToArray())
        {
            if (panel == this || panel.store != store || panel.closingPanel || !panel.ConsumerMode) continue;
            var other = panel.prefs;
            bool previous = other.UsesSystemProxy(other.Url);
            foreach (string key in changed)
            {
                if (!after.ProxyProviders.Contains(key)) other.ProxyProviders.Remove(key);
                else if (!other.ProxyProviders.Contains(key)) other.ProxyProviders.Add(key);
            }
            if (other.UsesSystemProxy(other.Url) == previous) continue;
            if (panel.MoreWork) panel.CancelWindowTasks();
            if (panel.working || panel.room != null)
                panel.Stop("这个模型的代理设置已更新，请重新发送要求。");
            panel.ResetModelContext();
            panel.UpdateModelFace();
        }
    }
}
