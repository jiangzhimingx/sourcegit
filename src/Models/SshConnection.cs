using System;
using System.Security.Cryptography;
using System.Text;

using SourceGit.RemoteClient;

namespace SourceGit.Models
{
    // Only this non-secret metadata is serialized in preferences.
    public sealed record SshConnection(string Host, string Port, string Root, string CredentialId)
    {
        public string Label => $"{Host}{(string.IsNullOrEmpty(Port) ? "" : ":" + Port)}   ·   {Root}";

        public string KeyFor(SshTarget target)
        {
            // An alias may be reassigned in ~/.ssh/config. Never use its old credential on a new endpoint.
            var identity = string.Join('\0', Host, Port, Root, target.User, target.HostName, target.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        }
    }
}
