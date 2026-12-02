using Ipc.Platform;

static class IndustrialRecovery
{
    public static void Run(string root)
    {
        var checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new Exception("FAIL IE01-RECOVERY " + message);
            checks++; Console.WriteLine("PASS IE01-RECOVERY " + message);
        }
        void Deny<T>(Action action, string message) where T : Exception
        {
            try { action(); } catch (T) { Check(true, message); return; }
            throw new Exception("Expected " + typeof(T).Name + ": " + message);
        }
        var release = Path.Combine(root, "epoch-release"); Directory.CreateDirectory(release);
        var declaration = Path.Combine(release, "application-release.json");
        File.WriteAllText(declaration, "{}");
        Deny<InvalidDataException>(() => RecoverySecurityPolicy.RequireRelease(release), "legacy release cannot omit recovery security epoch");
        File.WriteAllText(declaration, "{\"RecoverySecurityEpoch\":0}");
        Deny<InvalidDataException>(() => RecoverySecurityPolicy.RequireRelease(release), "release below security floor rejected");
        File.WriteAllText(declaration, "{\"RecoverySecurityEpoch\":1}");
        RecoverySecurityPolicy.RequireRelease(release); Check(true, "fixed release meets explicit security floor");
        Console.WriteLine("IE01-RECOVERY checks=" + checks + "; synthetic storage and core authorization only; Windows token/UAC NOT_RUN");
    }
}
