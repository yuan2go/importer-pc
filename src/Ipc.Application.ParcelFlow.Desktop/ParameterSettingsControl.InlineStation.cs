using System.Windows;
using System.Windows.Controls;
using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Application.ParcelFlow.Desktop;

public sealed partial class ParameterSettingsControl
{
    sealed record StationFormHosts(StackPanel Summary, StackPanel Station, StackPanel Left, StackPanel Right);
    StationFormHosts? inlineStation;

    internal void SetInlineStation(StackPanel? summary, StackPanel? station, StackPanel? left, StackPanel? right)
    {
        if (inlineStation is { } former)
        {
            former.Station.Loaded -= ResumeForm;
            former.Station.Unloaded -= SuspendForm;
            foreach (var panel in new[] { former.Summary, former.Station, former.Left, former.Right })
                panel.Children.Clear();
        }
        inlineStation = summary is null ? null : new(summary, station!, left!, right!);
        if (inlineStation is { } hosts)
        {
            // The inline form can be visible while this editor is outside the window's tree.
            hosts.Station.Loaded += ResumeForm;
            hosts.Station.Unloaded += SuspendForm;
        }
        subscriptions.Active = inlineStation is not null || IsLoaded;
        Render();
    }

    void RenderInlineStation(StationFormHosts hosts)
    {
        foreach (var panel in new[] { hosts.Summary, hosts.Station, hosts.Left, hosts.Right })
            panel.Children.Clear();
        if (Model is not { } model) return;

        var station = BuildStationIdentity(model);
        var stationFields = station.Body.Children.OfType<ParameterFormPanel>().Single();
        station.Body.Children.Remove(stationFields);
        station.Title = "本站与 RCS";
        hosts.Station.Children.Add(stationFields);

        foreach (var rcs in model.Components.Where(ParameterOwnership.IsRcs))
        {
            Input(stationFields, "RCS 服务地址", rcs, nameof(rcs.Target), rcs.InstanceId + "/Target", station,
                "HTTP(S) 地址，路径为 /rcs/sorter/api。");
            foreach (var key in new[] { RcsRequestPolicy.DestinationMode, RcsRequestPolicy.DestinationChuteCode, "no-dest-to-exp" })
                if (rcs.Parameters.FirstOrDefault(p => p.Field.Key == key) is { } parameter)
                    Parameter(stationFields, station, rcs, parameter);
            AddStationDetails(station, hosts.Station, rcs, "Param.RcsProtocol",
                SmParameterOwnership.StationRcsAdvancedKeys);
        }

        foreach (var reader in model.Readers.Where(r => r.Role is "left" or "right"))
        {
            var left = reader.Role == "left";
            var page = Page(2, left ? "左相机" : "右相机", "");
            var host = left ? hosts.Left : hosts.Right;
            var fields = new ParameterFormPanel();
            host.Children.Add(fields);
            foreach (var key in new[] { "device.ip", "device.serial" })
                if (reader.Parameters.FirstOrDefault(p => p.Field.Key == key) is { } parameter)
                    Parameter(fields, page, reader, parameter);
            if (left && model.CameraDiscoverer is not null)
            {
                var scan = CameraDiscoveryButton(model);
                scan.HorizontalAlignment = HorizontalAlignment.Left;
                scan.Margin = new(0, 0, 0, 8);
                host.Children.Insert(0, scan);
            }
            CameraCode(page, reader, fields);
            AddStationDetails(page, host, reader, "Settings.CameraAcquisition",
                SmParameterOwnership.StationCameraAdvancedKeys);
        }

        WatchProviders(model);
        ShowIssues(this, EventArgs.Empty);
    }

    void AddStationDetails(ObjectPage page, Panel host, CapabilityDraft draft, string label, IReadOnlyList<string> keys)
    {
        var fields = new ParameterFormPanel { TwoColumns = page.Category != 2 };
        foreach (var key in keys)
        {
            if (draft.Parameters.FirstOrDefault(p => p.Field.Key == key) is { } parameter)
                Parameter(fields, page, draft, parameter);
        }
        if (fields.Children.Count == 0) return;
        var expander = new Expander { Content = fields, Margin = new(0, 4, 0, 0) };
        expander.SetResourceReference(HeaderedContentControl.HeaderProperty, label);
        host.Children.Add(expander);
    }
}
