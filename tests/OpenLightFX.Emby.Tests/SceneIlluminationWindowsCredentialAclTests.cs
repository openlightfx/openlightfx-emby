using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;
using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

public sealed class SceneIlluminationWindowsCredentialAclTests
{
    [SupportedOSPlatform("windows")]
    [WindowsFact(DisplayName = "ILLUM-005 @unit worker secret ACL strips permissive inherited parent access")]
    public void CredentialAndStoreDirectoriesAreProtectedEvenWhenParentAllowsEveryone()
    {
        using var temp = new TempDir();
        var owner = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Current Windows SID is unavailable.");
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var parentAcl = new DirectorySecurity();
        parentAcl.SetOwner(owner);
        parentAcl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        parentAcl.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        parentAcl.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(temp.Path).SetAccessControl(parentAcl);

        var store = new SceneIlluminationWorkerConfigurationStore(temp.Path);
        var reservation = store.ReservePairing("http://127.0.0.1:8765", "windows-acl-request-0001",
            "olfxw_0123456789abcdef0123456789abcdef0123456789", "ABCDEFG234567");
        Assert.Equal("windows-acl-request-0001", reservation.RequestId);

        var privateDirectory = new DirectoryInfo(Path.Combine(temp.Path, "OpenLightFX", "scene-illumination"));
        AssertRestricted(privateDirectory.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner), owner);
        var credential = new FileInfo(Path.Combine(privateDirectory.FullName, "worker.credential"));
        AssertRestricted(credential.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner), owner);
        var bootstrap = new FileInfo(Path.Combine(privateDirectory.FullName, "pending-bootstrap.code"));
        AssertRestricted(bootstrap.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner), owner);
        Assert.DoesNotContain("ABCDEFG234567", File.ReadAllText(Path.Combine(privateDirectory.FullName, "worker-settings.json")));
    }

    [SupportedOSPlatform("windows")]
    private static void AssertRestricted(FileSystemSecurity acl, SecurityIdentifier owner)
    {
        Assert.True(acl.AreAccessRulesProtected);
        Assert.Equal(owner, acl.GetOwner(typeof(SecurityIdentifier)));
        var rules = acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        Assert.NotEmpty(rules);
        foreach (FileSystemAccessRule rule in rules)
        {
            Assert.False(rule.IsInherited);
            Assert.Equal(owner, rule.IdentityReference);
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        }
    }

    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "Windows ACL integration is unavailable on this operating system.";
        }
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "olfx-worker-acl-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
