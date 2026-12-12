using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Platform;
namespace Ipc.Assembly;

static class ParcelCli
{
    public static bool Management(string[] args)
    {
        if (!args.Contains("--action")) return false;
        var map = args.Chunk(2).ToDictionary(x => x[0], x => x.Length == 2 ? x[1] : throw new ArgumentException("Missing value"));
        if (map.Keys.Any(x => x is not ("--action" or "--file" or "--sha256" or "--destination" or "--data-root"))) throw new ArgumentException("Unknown maintenance option");
        if (map["--action"].StartsWith("extension-", StringComparison.Ordinal))
            throw new NotSupportedException("SM当前全部使用内置驱动和组件，外置扩展已停用。");
        if (map["--action"] == "verify-analysis-backup")
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            try
            {
                if (map.Count != 2 || !map.TryGetValue("--file", out var file) || string.IsNullOrWhiteSpace(file))
                    throw new ArgumentException("Expected --action verify-analysis-backup --file <offline database>");
                Console.WriteLine(Wire.Encode(ParcelAnalysisBackup.Verify(file, ParcelAssembly.Definition(), budget.Token)));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
                Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException or OperationCanceledException or
                ArgumentException or InvalidOperationException or FormatException or OverflowException)
            {
                Console.Error.WriteLine(Wire.Encode(new { Status = "BackupRefused", Reason = error.Message }));
                Environment.ExitCode = 2;
            }
            return true;
        }
        if (map["--action"] == "installed-location")
        {
            Console.WriteLine(Wire.Encode(DeploymentMedia.ReadInstalled(AppContext.BaseDirectory, ParcelAssembly.Definition().Id)));
            return true;
        }
        if (map["--action"] is "runtime-check" or "runtime-prepare")
        {
            if (map["--action"] == "runtime-prepare") ParcelRuntimeSetup.Prepare();
            MachineRuntimePolicy.RequireRuntimeIdentity();
            Console.WriteLine(Wire.Encode(new
            {
                Status = OperatingSystem.IsWindows() ? "RuntimeIdentityChecked" : "PortableDevelopmentOnly",
                WindowsPolicyChecked = OperatingSystem.IsWindows(),
                PersistentWrites = map["--action"] == "runtime-check" ? 0 : (int?)null,
                BusinessDataWrites = 0,
                MachineSetupAllowed = map["--action"] == "runtime-prepare"
            }));
            return true;
        }
        if (map["--action"] == "business-identity")
        {
            var assembly = ParcelAssembly.Definition().GetType().Assembly;
            Console.WriteLine(Wire.Encode(new
            {
                ApplicationId = ParcelAssembly.Definition().Id,
                BusinessVersion = BusinessCompatibility.VersionOf(assembly),
                BusinessAssembly = Path.GetFileName(assembly.Location),
                CompatibilitySha256 = BusinessCompatibility.Fingerprint(assembly),
                Declaration = BusinessCompatibility.Read(assembly)
            }));
            return true;
        }
        if (map["--action"] is "deployment-identity" or "deployment-check")
        {
            var file = Path.GetFullPath(map["--file"]);
            var launch = new BusinessLaunch(Path.GetDirectoryName(file)!, map.GetValueOrDefault("--data-root", Path.Combine(Path.GetDirectoryName(file)!, "data")), null, null);
            var businessAssembly = ParcelAssembly.Definition().GetType().Assembly;
            var factory = new ParcelCapabilityFactory(launch, BusinessCompatibility.Read(businessAssembly));
            try
            {
                var c = factory.Normalize(Wire.Decode<ParcelConfiguration>(File.ReadAllText(file)));
                var errors = ParcelAssembly.Definition().Validate(c);
                if (errors.Length != 0) throw new InvalidDataException(string.Join("; ", errors));
                if (map["--action"] == "deployment-check") factory.Validate(c);
                Console.WriteLine(Wire.Encode(new
                {
                    Status = map["--action"] == "deployment-check" ? "PreflightPassed" : "IdentityOnly",
                    ConfigurationHash = Wire.Hash(Wire.Encode(c)),
                    HostContractSha256 = Wire.FileHash(typeof(Wire).Assembly.Location),
                    ApplicationContractSha256 = Wire.FileHash(typeof(IParcelApplication).Assembly.Location),
                    NormalizedConfiguration = c,
                    ExternalCalls = 0,
                    PhysicalReadiness = "NOT_VERIFIED"
                }));
                return true;
            }
            finally { factory.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        }
        if (map["--action"] is "maintenance-inspect" or "diagnostic-export")
        {
            var database = Path.GetFullPath(map["--file"]);
            var definition = ParcelAssembly.Definition();
            Console.WriteLine(Wire.Encode(map["--action"] == "diagnostic-export"
                ? ParcelRepository.ExportDiagnostics(database, map["--destination"], definition) : ParcelRepository.InspectMaintenance(database, definition)));
            return true;
        }
        Console.Error.WriteLine(Wire.Encode(new { Status = "UnsupportedAction", Reason = "Unsupported parcel maintenance action" }));
        Environment.ExitCode = 2;
        return true;
    }
    static BusinessReceipt EmitAt(IParcelApplication app, BusinessCommand command)
    {
        var input = Wire.Decode<ReferencePositionInput>(command.Value!);
        return new(app.EmitReferenceAt(input.PositionId, command.Owner!, input.Code, command.Id) ? "Enqueued" : "Rejected", "Explicit position-scoped simulation observation", command.ExpectedRevision);
    }
    sealed record ReferencePositionInput(string PositionId, string Code);
    public static async Task<string> Command(IParcelApplication app, string line)
    {
        if (line == "snapshot") return Wire.Encode(await app.SnapshotAsync().ConfigureAwait(false));
        var c = Wire.Decode<BusinessCommand>(line);
        // Credentials arrive on stdin, never command-line arguments or diagnostics.
        // Use the same local password and Windows approval policy as desktop clients.
        if (c.Kind is "ConfigureManagementPassword" or "EnterManagementMode" or "ExitManagementMode")
        {
            var management = (IWorkstationAdministration)app;
            string status;
            if (c.Kind == "ConfigureManagementPassword") await management.ConfigureManagementPasswordAsync(c.Value!).ConfigureAwait(false);
            else if (c.Kind == "ExitManagementMode") await management.ExitManagementModeAsync().ConfigureAwait(false);
            else
            {
                status = await management.EnterManagementModeAsync(c.Value!).ConfigureAwait(false) ? "Authorized" : "Rejected";
                return Wire.Encode(new BusinessReceipt(status, "Management credential checked", (await app.SnapshotAsync().ConfigureAwait(false)).Revision));
            }
            return Wire.Encode(new BusinessReceipt(c.Kind == "ConfigureManagementPassword" ? "PasswordConfigured" : "ManagementExited", "Management service completed", (await app.SnapshotAsync().ConfigureAwait(false)).Revision));
        }
        if (c.Kind == "History") return Wire.Encode(await app.HistoryAsync(c.Owner is null ? long.MaxValue : long.Parse(c.Owner, System.Globalization.CultureInfo.InvariantCulture), c.Value is null ? 50 : int.Parse(c.Value, System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false));
        if (c.Kind == "Operation") return Wire.Encode(await app.OperationAsync(c.Owner!).ConfigureAwait(false));
        var result = c.Kind switch
        {
            "EmitReferenceAt" => EmitAt(app, c),
            "ReconnectDevice" => await app.ReconnectDeviceAsync(c.Owner!).ConfigureAwait(false),
            "EmitReference" => new BusinessReceipt(app.EmitReference(c.Owner!, c.Value!, c.Id) ? "Enqueued" : "Rejected", "Explicit simulation camera observation", c.ExpectedRevision),
            "EmitWeight" => new BusinessReceipt(app.EmitReferenceWeight(Wire.Decode<WeightMeasurement>(c.Value!)) ? "Enqueued" : "Rejected", "Explicit simulation scale observation", c.ExpectedRevision),
            "Login" => await app.LoginAsync(c.Owner!, c.Value!).ConfigureAwait(false),
            "AuthorizeMaintenance" => await app.AuthorizeMaintenanceAsync(c.Value!).ConfigureAwait(false),
            "Logout" => await app.LogoutAsync().ConfigureAwait(false),
            "Reconcile" => await app.ReconcileAsync(c.Owner!, c.Value).ConfigureAwait(false),
            "Reconnect" => await app.ReconnectAsync().ConfigureAwait(false),
            "ValidateConfiguration" => await app.ValidateConfigurationAsync(Wire.Decode<ParcelConfiguration>(c.Value!)).ConfigureAwait(false),
            "StageConfiguration" => await app.StageConfigurationAsync(c.ExpectedRevision, Wire.Decode<ParcelConfiguration>(c.Value!), c.Owner).ConfigureAwait(false),
            _ => await app.CommandAsync(c).ConfigureAwait(false)
        };
        return Wire.Encode(result);
    }
}
