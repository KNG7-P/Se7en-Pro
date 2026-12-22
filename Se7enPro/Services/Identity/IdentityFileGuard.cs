using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Se7enPro.Services;

internal static class IdentityFileGuard
{

    internal static void RepairAetherKeys(string directory)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(directory)) return;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is not { } user ||
                !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) ||
                (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return;

            foreach (var name in new[] { "aether.toml", "aether-secondary.toml", "aether-masque.toml",
                "aether-masque-secondary.toml", "aether-masque-gool.toml" })
            {
                var file = new FileInfo(Path.Combine(directory, name));
                if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                try
                {
                    var acl = file.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
                    if (!acl.AreAccessRulesProtected ||
                        acl.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner ||
                        !owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)) continue;
                    bool admin = false, system = false, other = false;
                    foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, false, typeof(SecurityIdentifier)))
                    {
                        var sid = (SecurityIdentifier)rule.IdentityReference;
                        if (rule.AccessControlType != AccessControlType.Allow) other = true;
                        else if (sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)) admin = true;
                        else if (sid.IsWellKnown(WellKnownSidType.LocalSystemSid)) system = true;
                        else other = true;
                    }
                    if (!admin || !system || other) continue;
                    acl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.Modify, AccessControlType.Allow));
                    file.SetAccessControl(acl);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    public static bool RestrictToCurrentUser(string dir, out string? error)
    {
        error = null;
        try
        {
            var sd = new System.Security.AccessControl.DirectorySecurity();
            sd.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var sids = new List<System.Security.Principal.SecurityIdentifier>
            {
                new(System.Security.Principal.WellKnownSidType.LocalSystemSid, null),
                new(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null),
            };
            try
            {
                using var current = System.Security.Principal.WindowsIdentity.GetCurrent();
                if (current.User is not null)
                {
                    sids.Add(new System.Security.Principal.SecurityIdentifier(current.User.Value!));
                }
            }
            catch { }

            foreach (var sid in sids)
            {
                sd.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    sid,
                    System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.InheritanceFlags.ContainerInherit |
                    System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                    System.Security.AccessControl.PropagationFlags.None,
                    System.Security.AccessControl.AccessControlType.Allow));
            }

            new DirectoryInfo(dir).SetAccessControl(sd);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}