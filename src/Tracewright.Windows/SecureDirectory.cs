using System.Security.AccessControl;
using System.Security.Principal;

namespace Tracewright.Windows;

/// <summary>Locks %ProgramData%\Tracewright to SYSTEM + Administrators. ProgramData lets Users create folders, so a
/// standard user could pre-create it (and own it) or plant a junction, then read reports or redirect SYSTEM's writes.</summary>
public static class SecureDirectory
{
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    /// <summary>Secures <paramref name="runsRoot"/>'s parent (…\Tracewright) and the root itself.</summary>
    public static void Ensure(string runsRoot)
    {
        foreach (var dir in new[] { Path.GetDirectoryName(runsRoot)!, runsRoot })
        {
            var info = new DirectoryInfo(dir);
            if (!info.Exists) info.Create();
            info.Refresh();
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new UnauthorizedAccessException($"{dir} is a reparse point (junction/symlink); refusing to write there.");
            var sec = info.GetAccessControl();
            var owner = sec.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner is null || (owner != System && owner != Admins))
            {
                // Take ownership back (we are elevated) before tightening, so a user-owned folder can't regain access.
                sec.SetOwner(Admins);
            }
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (FileSystemAccessRule rule in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                sec.RemoveAccessRuleAll(rule);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            sec.AddAccessRule(new FileSystemAccessRule(System, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(Admins, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(sec);
        }
    }
}
