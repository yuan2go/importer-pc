using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Application.Sportmaster;
using Ipc.Platform;

static class LastGoodConfigurationChecks
{
    public static async Task Run(string root)
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            Console.WriteLine("PASS LAST GOOD " + message);
        }

        var flow = new SportmasterFlow();
        var seed = flow.InitialConfiguration();
        var launch = new BusinessLaunch(Path.Combine(root, "config"), Path.Combine(root, "data"), null, null);
        Directory.CreateDirectory(launch.ConfigurationDirectory);
        Wire.AtomicWrite(Path.Combine(launch.ConfigurationDirectory, "business.json"), seed);
        var directory = Path.Combine(launch.DataRoot, seed.Mode.ToString(), seed.StationId, seed.ApplicationId);
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "configuration.json");
        var priorFile = ConfigurationRevisions<ParcelConfiguration>.LastGoodPath(file);
        var ledger = new ConfigurationRevisions<ParcelConfiguration>(file, seed, flow.Validate);
        ledger.BeginEffectiveStartup();
        ledger.CompleteEffectiveStartup();
        var candidate = seed with { TimeoutMs = seed.TimeoutMs + 100 };
        ledger.Stage(ledger.Current.Revision, candidate);
        Check(!File.Exists(priorFile), "staging a candidate never replaces the last working configuration");
        ledger.BeginActivation(_ => true, _ => { });
        ledger.ConfirmActivation(ledger.Current.Activation!.Id);
        Check(ConfigurationRevisions<ParcelConfiguration>.ReadCurrentEnvelope(File.ReadAllText(priorFile)).Effective.TimeoutMs == seed.TimeoutMs,
            "activation saves the exact previous Effective");
        var third = candidate with { TimeoutMs = candidate.TimeoutMs + 100 };
        ledger.ApplyLive(ledger.Current.Revision, third);
        Check(ConfigurationRevisions<ParcelConfiguration>.ReadCurrentEnvelope(File.ReadAllText(priorFile)).Effective.TimeoutMs == candidate.TimeoutMs,
            "live save retains exactly the latest prior Effective");
        await using var maintenance = new ParcelStartupMaintenance(launch, flow, () => new ManualSupplyHarness.ManualFactory(launch), () => { });
        var selected = maintenance.FindLastGoodConfiguration()!;
        using (var occupied = new ResourceLease(directory, ["application-owner"]))
        {
            try { await maintenance.RestoreLastGoodConfigurationAsync(selected); throw new InvalidOperationException("restored while owner was running"); }
            catch (IOException) { Check(true, "a running owner prevents offline restore"); }
        }
        ledger.Stage(ledger.Current.Revision, seed);
        try { await maintenance.RestoreLastGoodConfigurationAsync(selected); throw new Exception("stale selection replaced new configuration"); }
        catch (InvalidOperationException) { Check(true, "a changed current configuration invalidates the restore selection"); }
        var revision = ledger.Current.Revision;
        await maintenance.RestoreLastGoodConfigurationAsync(maintenance.FindLastGoodConfiguration()!);
        var restored = ConfigurationRevisions<ParcelConfiguration>.ReadCurrentEnvelope(File.ReadAllText(file));
        Check(restored.Effective.TimeoutMs == candidate.TimeoutMs && restored.Revision > revision && restored.Pending is null &&
            restored.Confirmation is { Required: true }, "rollback restores the prior configuration and requires actual startup confirmation");
        File.WriteAllText(file, "{malformed");
        await maintenance.RestoreLastGoodConfigurationAsync(maintenance.FindLastGoodConfiguration()!);
        Check(ConfigurationRevisions<ParcelConfiguration>.ReadCurrentEnvelope(File.ReadAllText(file)).Effective.TimeoutMs == candidate.TimeoutMs &&
            !Directory.EnumerateFiles(directory, "*.db").Any(), "a corrupt configuration can be restored without creating a database");
    }
}
