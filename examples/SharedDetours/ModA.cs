using System;
using APIShared;
using APIShared.NativeSites;

// Compile independently against APIShared.dll. Call synchronously during LibraryLoaded.
// Supply your own audited image hash, entry RVA and exact displaced instructions.
public static class ModA
{
    public static DetourGroup Register(string hash, int rva, byte[] bytes)
    {
        var client = ApiShared.ForMod("example.shared.A");
        var target = new DetourTarget(hash, rva, bytes, DetourSignature.Int32PointerThreeInt32);
        var entry = new DetourRegistration(target, "adjust",
            (ref DetourCall call) => call.First += 1,
            (ref DetourCall call) => call.Result += 10,
            0, (ref DetourCall call) =>
            {
                // Cleanup runs in reverse order, even for vetoes. Use this phase
                // to release resources held in call.State, if any.
                var resource = call.State as IDisposable;
                if (resource != null) resource.Dispose();
            });
        DetourGroup group;
        string reason;
        if (!client.TryRegisterGroup("feature", new[] { entry }, out group, out reason))
            throw new InvalidOperationException(reason);
        return group;
    }
}
