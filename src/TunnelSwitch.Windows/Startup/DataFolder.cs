using System.Security.AccessControl;
using System.Security.Principal;

namespace TunnelSwitch.Windows.Startup;

public static class DataFolder
{
    /// <summary>
    /// Creates %ProgramData%\TunnelSwitch with SYSTEM and Administrators full control and Users read-only,
    /// with inheritance from ProgramData (including CREATOR OWNER write) removed.
    /// </summary>
    public static void EnsureSecured(string path)
    {
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));

        var directory = new DirectoryInfo(path);
        if (directory.Exists)
        {
            var owner = directory.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || owner is not SecurityIdentifier sid
                || !(sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || sid.IsWellKnown(WellKnownSidType.LocalSystemSid)))
            {
                throw new System.Security.SecurityException($"Check the owner and location of {path} before using it for administrator settings.");
            }
            directory.SetAccessControl(security);
        }
        else
        {
            security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            directory.Create(security);
        }
    }
}
