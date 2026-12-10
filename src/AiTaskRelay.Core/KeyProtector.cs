namespace AiTaskRelay.Core;

public interface IKeyProtector
{
    byte[] Protect(byte[] key);
    byte[] Unprotect(byte[] protectedKey);
}
