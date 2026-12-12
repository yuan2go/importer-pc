using Ipc.Application.Contracts;
using Ipc.Platform;
using Ipc.Platform.Storage;

namespace Ipc.Application.ParcelFlow;

// Metadata only. Neither the application-owner lease nor a SQLite reader is
// side-effect free. Check before taking the lease and re-read under ownership.
internal sealed record ParcelStationDirectory(string? DatabasePath, string[] Markers,
    ConfigurationRevision<ParcelConfiguration>? Envelope, string? LedgerHash)
{
    internal const string Overload = "overload.json";
    static readonly string[] Protection = ["MIGRATION-SOURCE-FENCED.json", "RESTORE-INCOMPLETE.json", "RESTORED-ISOLATED.json", Overload];

    internal static ParcelStationDirectory Inspect(string directory, string application, ParcelConfiguration? seed = null)
    {
        RecoveryFiles.RequireOrdinaryAncestors(directory);
        var database = Path.Combine(directory, application + ".db");
        var existing = Database.HasMainFile(database);
        // A placeholder cannot establish the presence of a SQLite header.
        if (existing && new FileInfo(database).Length < 100)
            throw new InvalidDataException("业务库文件不完整。请保留原目录，检查本站原有数据库。" + database);
        var markers = Protection.Where(name => Present(Path.Combine(directory, name))).ToArray();
        var ledger = Path.Combine(directory, "configuration.json");
        ConfigurationRevision<ParcelConfiguration>? envelope = null;
        string? hash = null;
        if (Present(ledger))
        {
            const int limit = 4 * 1024 * 1024;
            if (new FileInfo(ledger).Length > limit) throw new InvalidDataException("原配置账超出检查预算，请保留原件。");
            var bytes = File.ReadAllBytes(ledger);
            if (bytes.Length > limit) throw new InvalidDataException("原配置账超出检查预算，请保留原件。");
            using var reader = new StreamReader(new MemoryStream(bytes));
            envelope = ConfigurationRevisions<ParcelConfiguration>.ReadCurrentEnvelope(reader.ReadToEnd());
            hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            if (envelope.Effective is null || envelope.Effective.ApplicationId != application)
                throw new InvalidDataException("原配置账与本站应用不符，请检查原目录。");
            seed ??= envelope.Effective;
            RequireIdentity(seed, envelope.Effective);
            if (envelope.Pending is { } pending) RequireIdentity(seed, pending);
            ParcelMachineOrigin.Require(directory, seed);
        }
        else if (existing || Present(Path.Combine(directory, ParcelMachineOrigin.FileName)))
            throw new InvalidDataException("原数据库或机器身份仍在，但配置账缺失。请保留原目录并核对本站配置。" + directory);

        if (!existing)
        {
            if (markers.Length != 0 || Present(ConfigurationRevisions<ParcelConfiguration>.LastGoodPath(ledger)) ||
                Present(Path.Combine(directory, "runtime-progress.json")) || envelope is not null && !IsFirstSetup(envelope))
                throw new InvalidDataException("业务库缺失，仍有启动记录或存储保护标记。请保留原目录，检查本站原有数据库。" + directory);
            foreach (var name in new[] { "receipts", "images", "parcel-pictures", "camera-inspection" })
            {
                var path = Path.Combine(directory, name);
                if (Present(path, folder: true) && Directory.EnumerateFileSystemEntries(path).Any())
                    throw new InvalidDataException("业务库缺失，仍有回执或图片记录。请保留原目录，检查本站原有数据库。" + path);
            }
        }
        return new(existing ? database : null, markers, envelope, hash);
    }

    static bool IsFirstSetup(ConfigurationRevision<ParcelConfiguration> ledger) =>
        ledger is { Activation: null, Failure: null, Confirmation: { Required: true, State: "Required", Attempts.Length: 0, ConfirmedAt: null, ConfirmedBy: null } } &&
        ledger is { Status: "ConfirmationRequired", Pending: null, InitialRepair: null } or { Status: "PendingRestart", Pending: not null };

    internal static void RequireIdentity(ParcelConfiguration original, ParcelConfiguration candidate)
    {
        if (original.ApplicationId != candidate.ApplicationId || original.StationId != candidate.StationId || original.Mode != candidate.Mode)
            throw new InvalidDataException("原Application、站和模式不能由启动修复改变");
        if (candidate.SchemaVersion != 3) throw new InvalidDataException("不得降级或摊平原拓扑");
    }

    static bool Present(string path, bool folder = false)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != folder)
            throw new InvalidDataException("本站文件路径异常，请检查原目录。" + path);
        return true;
    }
}
