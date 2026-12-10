using System.Runtime.Versioning;
using System.Security.Cryptography;
using AiTaskRelay.Core;

namespace AiTaskRelay.Platform.Windows;

[SupportedOSPlatform("windows")]
public sealed class CurrentUserKeyProtector : IKeyProtector
{
    public byte[] Protect(byte[] key) => ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser);
    public byte[] Unprotect(byte[] protectedKey) => ProtectedData.Unprotect(protectedKey, null, DataProtectionScope.CurrentUser);
}
