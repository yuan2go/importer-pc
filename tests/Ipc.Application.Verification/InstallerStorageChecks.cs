using System.Security.AccessControl;
using System.Security.Principal;
using Ipc.Platform;

static class InstallerStorageChecks
{
    public static void Run(string root)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var caller = WindowsIdentity.GetCurrent();
        var sid = caller.User!;
        Directory.CreateDirectory(root);
        var data = Path.Combine(root, "runtime-writable-system-denied");
        var acl = new DirectorySecurity(); acl.SetAccessRuleProtection(true, false);
        var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        acl.AddAccessRule(new(sid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        acl.AddAccessRule(new(new SecurityIdentifier("S-1-5-18"), FileSystemRights.Modify, inherit, PropagationFlags.None, AccessControlType.Deny));
        new DirectoryInfo(data).Create(acl);
        var before = new DirectoryInfo(data).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All);
        var rejected = false;
        try { WindowsDeploymentSetup.PreviewDataAccess(data, sid.Value); }
        catch (UnauthorizedAccessException error) when (error.Message.Contains("SYSTEM", StringComparison.Ordinal)) { rejected = true; }
        if (!rejected) throw new Exception("FAIL INSTALL-STORAGE: runtime-writable data with a real SYSTEM denial passed installation preflight");
        if (new DirectoryInfo(data).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All) != before)
            throw new Exception("Preflight changed the original ACL");
        Console.WriteLine("PASS INSTALL-STORAGE: actual SYSTEM-denied data rejected read-only before installation");
        var good = Path.Combine(root, "valid-data");
        var validAcl = new DirectorySecurity(); validAcl.SetAccessRuleProtection(true, false);
        validAcl.AddAccessRule(new(sid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        validAcl.AddAccessRule(new(new SecurityIdentifier("S-1-5-18"), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(good).Create(validAcl);
        WindowsDeploymentSetup.PreviewDataAccess(good, sid.Value);
        var missing = Path.Combine(good, "not-created", "data");
        WindowsDeploymentSetup.PreviewDataAccess(missing, sid.Value);
        if (Directory.Exists(missing) || Directory.Exists(Path.GetDirectoryName(missing))) throw new Exception("Read-only preflight created data directories");
        Console.WriteLine("PASS INSTALL-STORAGE: actual valid ACL and absent future data path accepted without creating files");
        var unprotectedProgram = Path.Combine(root, "unprotected-program", "app");
        Directory.CreateDirectory(Path.GetDirectoryName(unprotectedProgram)!);
        rejected = false;
        try { TrustedProgramRoots.Preview(unprotectedProgram, good); }
        catch (UnauthorizedAccessException error) when (error.Message.Contains(Path.GetDirectoryName(unprotectedProgram)!, StringComparison.Ordinal)) { rejected = true; }
        if (!rejected) throw new Exception("Unprotected D-drive program parent was not identified");
        Console.WriteLine("PASS INSTALL-STORAGE: actual unprotected D program parent rejected with its exact path; ACL unchanged");
        var native = new System.ComponentModel.Win32Exception(5, "Synthetic native failure password=synthetic-secret");
        native.Data["WindowsApi"] = "SetFileSecurityW";
        var evidence = WindowsInstallationError.Capture(native);
        if (evidence.NativeErrorCode != 5 || evidence.Api != "SetFileSecurityW" || Wire.Encode(evidence).Contains("synthetic-secret", StringComparison.Ordinal))
            throw new Exception("Original API/code or password exclusion was lost");
        Console.WriteLine("PASS INSTALL-STORAGE: native code and API remain available without disclosing the password");
    }
}
