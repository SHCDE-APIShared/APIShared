using System;
using System.Linq;
using System.Runtime.InteropServices;
using APIShared.Internal;
using APIShared.NativeSites;
using BepInEx.Logging;
using Iced.Intel;
using RedBird.Abstractions.Hooks.Transaction;
using RedBird.X64.Hooks;
using RedBird.X64.Extensions;
using SHCDESE.API.LowLevel;
using SHCDESE.Interop;
using static Iced.Intel.AssemblerRegisters;

namespace APIShared.Health
{
    // The health service owns special building fire because even an HP-only provider
    // can change its reset scale. Other damage sites require an explicit startup request.
    internal static unsafe class DamageNative
    {
        internal const string Group = "Health.Damage", FireGroup = "Health.BuildingFire";
        internal const int Launch = 0x9B9D1, Melee = 0x199235, Fire = 0x1924DC, Body = 0x19311B,
            Direct = 0x7EE5E, Area = 0x7E265, Disease = 0x1928E0, Pit = 0xC71D8, Volley = 0xDD8D5,
            Collapse = 0xC1C19, Shield = 0x19309C, ShieldDone = 0x1930FB, FireShield = 0x192490,
            Heavy = 0x192F7E, BuildingFire = 0xC65D8, FireReset = 0xC65EF;
        internal sealed class Site
        {
            internal readonly int Rva;
            internal readonly byte[] Bytes, Next;
            internal readonly HookHandle<X64InlineHook> Handle = new HookHandle<X64InlineHook>();
            internal Site(int rva, string bytes, string next)
            { Rva = rva; Bytes = NativeInlineStub.Hex(bytes); Next = NativeInlineStub.Hex(next); }
        }
        internal const string DirectGroup = "Health.DirectBuildingDamage";
        private static readonly NativeHookPublicationState DirectPublication = new NativeHookPublicationState();
        internal static readonly Site[] DirectSites = {
            new Site(Direct,"66412BD1664189942F680100004183FD01","0F8512010000"),
        };
        internal static readonly Site[] Sites ={
            new Site(Heavy,"413BDA0F8E7FFDFFFF664289BC0EF8080000","664585DB"),
            new Site(Launch,"4585ED7407668986BA00000085DB","7433"),
            new Site(Melee,"458B8434200A0000452BC745898434200A0000","6683FF51"),
            new Site(Fire,"448B83200A0000442BC1448983200A0000","4183F951"),
            new Site(Body,"428B840E200A000033C92BC3664283BC0EE6060000514289840E200A0000","7509"),
            new Site(Area,"8D0CB666442BC6448BCA664589842A68010000","8D0C48"),
            new Site(Disease,"4229943E200A0000428B843E200A0000","85C0"),
            new Site(Pit,"85C07F3233C06647899418F88C7E06","B972000000"),
            new Site(Volley,"42299437208E7E064283BC37208E7E0600","7F76"),
            new Site(Collapse,"428B8439208E7E062BC242898439208E7E06","85C0"),
            new Site(ShieldDone,"450FBFC0488D0D8A1333060FBFD241B92C010000","E84CF8E6FF"),
            new Site(Shield,"460FBF840E1E070000400FB6EF420FBF940E1C070000","3BCB"),
            new Site(FireShield,"458D41B06683FA648BC78D4A9C660F47C1668983B60A0000","EB06")
        };
        internal static readonly Site[] FireSites = {
            new Site(BuildingFire,"66FF8A680100006639B268010000","7D44"),
            new Site(FireReset,"4869C82C030000B8F40100006689841968010000","488BCB")
        };
        private static readonly NativeHookPublicationState FirePublication = new NativeHookPublicationState();
        internal static NativeSiteSpan[] Spans(Site[] sites) => sites.Select(s => new NativeSiteSpan(s.Rva, s.Bytes.Length, NativeSiteMode.Exclusive)).ToArray();
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static CrusaderLibraryLoadContext context;
        private static ManualLogSource log;
        // Process lifetime words: callback demand, relative fire, protection requests,
        // direct entries and suppressed nonlethal gate hits. No managed call for protection alone.
        internal const int Requests = 8, Entries = 12, Protected = 16, StateSize = 20;
        internal static bool ProtectionAvailable => DirectPublication.IsReady && !directFailed;
        private static bool directFailed;
        internal static int Counter(int offset) => System.Threading.Volatile.Read(ref *(int*)((byte*)flag + offset));
        internal static void ChangeProtection(int delta) =>
            System.Threading.Interlocked.Add(ref *(int*)((byte*)flag + Requests), delta);
        private static IntPtr flag;
        private static bool scaledFire;
        private static bool fireFailed;
        internal static void SetFireScale(bool on)
        {
            if (scaledFire == on || !FirePublication.IsReady || fireFailed && on) return;
            Marshal.WriteInt32(flag, 4, on ? 1 : 0);
            scaledFire = on;
        }
        private static ulong thunk;
        private static string failure;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void Handler(int site, int post, ulong* frame);
        private static readonly Handler Callback = HealthRuntime.DamageCallback;
        internal static ulong UnitManager => (ulong)context.ModuleHandle.ToInt64() + 0x67E8400UL;
        internal static bool Active => Publication.IsReady && failure == null;
        internal static void SetDemand(bool on) { if (flag != IntPtr.Zero) Marshal.WriteInt32(flag, on && Active ? 1 : 0); }
        internal static void Bind(CrusaderLibraryLoadContext library, string hash, ManualLogSource logger)
        {
            if (string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase))
            {
                context = library; log = logger;
                if (!FirePublication.IsReady) Publish(FireGroup, FirePublication, FireSites);
            }
        }
        private static ulong Address(Site s) => (ulong)context.ModuleHandle.ToInt64() + (uint)s.Rva;
        private static NativeInlineStub.Generator Generator(Site s) =>
            (a, o, back) => Emit(a, o, s.Rva, (ulong)flag.ToInt64(), thunk);
        private static byte[] Expected(Site s, ulong address) =>
            NativeInlineStub.ExpectedStub(Address(s), s.Bytes, s.Bytes.Length, Generator(s), address, "Damage instruction span differs.");
        private static void Verify(Site[] sites, bool installed)
        {
            foreach (var s in sites)
            {
                if (s.Rva == Direct && !NativeInlineStub.ReadLive(context.ModuleHandle,
                    s.Rva + s.Bytes.Length, s.Next.Length).SequenceEqual(s.Next))
                    throw new InvalidOperationException("Direct damage bridge branch changed at 7EE6F.");
                NativeInlineStub.Verify(s.Handle, Address(s), s.Bytes.Length, installed,
                    entry => Expected(s, entry), check => "Damage RVA " + s.Rva.ToString("X") + " differs: " + check);
            }
        }
        internal static void Recheck()
        {
            try
            {
                if (DirectPublication.IsReady && !directFailed)
                {
                    try { Verify(DirectSites, true); }
                    catch
                    {
                        directFailed = true;
                        Marshal.WriteInt32(flag, Requests, 0);
                        throw;
                    }
                }
                if (FirePublication.IsReady) Verify(FireSites, true);
            }
            catch (Exception ex)
            {
                SetFireScale(false); fireFailed = true; failure = ex.Message;
                SetDemand(false); NativeApiLog.Error(log, failure);
            }
            if (!Active) return;
            try { Verify(Sites, true); }
            catch (Exception ex) { failure = ex.Message; SetDemand(false); NativeApiLog.Error(log, failure); }
        }
        internal static void ValidateLayout()
        {
            HealthNativeObserver.ValidateLayout();
            if (sizeof(GameProjectile) != 0xE8 || Marshal.OffsetOf<GameProjectile>(nameof(GameProjectile.r_SourceUnitId)).ToInt32() != 0xB6 ||
                Marshal.OffsetOf<GameProjectile>(nameof(GameProjectile.r_ProjectileType)).ToInt32() != 0x3E ||
                Marshal.OffsetOf<GameProjectile>(nameof(GameProjectile.r_GlobalId)).ToInt32() != 0x44 ||
                Marshal.OffsetOf<GameUnit>(nameof(GameUnit.r_DemolisherShieldHealth)).ToInt32() != 0x45A)
                throw new InvalidOperationException("Damage layout mismatch.");
        }
        internal static void EnsureDirect()
        {
            if (directFailed || !FirePublication.IsReady)
                throw new InvalidOperationException("Direct building damage unavailable.");
            if (!DirectPublication.IsReady) Publish(DirectGroup, DirectPublication, DirectSites);
        }

        internal static void Install()
        {
            if (Active) return;
            if (!FirePublication.IsReady) throw new InvalidOperationException("Building fire unavailable.");
            EnsureDirect();
            Publish(Group, Publication, Sites);
        }

        private static void Publish(string name, NativeHookPublicationState publication, Site[] sites)
        {
            if (failure != null || context == null || !NativeInlinePatchWindow.IsOpen || !UnityMainThreadDispatch.IsMainThread)
                throw new InvalidOperationException(failure ?? "Damage requires audited startup on the Unity thread.");
            var group = new NativeInlineStubGroup(name, publication);
            try
            {
                if (name == FireGroup)
                {
                    HealthNativeObserver.ValidateLayout();
                    flag = Marshal.AllocHGlobal(StateSize);
                    new Span<byte>((void*)flag, StateSize).Clear();
                    thunk = (ulong)Marshal.GetFunctionPointerForDelegate(Callback).ToInt64();
                }
                else if (name == DirectGroup) HealthNativeObserver.ValidateLayout();
                else ValidateLayout();
                foreach (var s in sites)
                {
                    if (!NativeInlineStub.SnapshotMatches(context.Memory, s.Rva, s.Bytes) ||
                        !NativeInlineStub.SnapshotMatches(context.Memory, s.Rva + s.Bytes.Length, s.Next) ||
                        !NativeInlineStub.ReadLive(context.ModuleHandle, s.Rva, s.Bytes.Length).SequenceEqual(s.Bytes) ||
                        !NativeInlineStub.AcceptsLiveBoundary(NativeInlineStub.ReadLive(context.ModuleHandle,
                            s.Rva + s.Bytes.Length, Math.Max(6, s.Next.Length)), s.Next) ||
                        NativeInlineStub.ProbeDisplacement(Address(s), s.Bytes.Length) != s.Bytes.Length)
                        throw new InvalidOperationException("Damage bytes changed or foreign patch at RVA " + s.Rva.ToString("X"));
                    Expected(s, Address(s) + NativeInlineStub.PreflightStubOffset);
                }
                group.Claim(Spans(sites));
                group.Begin(context.Region);
                foreach (var s in sites) group.Add(s.Handle, Address(s), Generator(s), s.Bytes.Length);
                var result = group.Commit("Incomplete damage hook preparation.");
                Verify(sites, false);
                group.Publish(result, typeof(DamageNative), () => Verify(sites, true));
                NativeApiLog.Info(log, name + " reference-rva " + string.Join(", ", sites.Select(s => s.Rva.ToString("X"))));
            }
            catch (Exception ex)
            {
                failure = ex.Message;
                group.RollbackUnpublished(() => {
                    if (name == FireGroup && flag != IntPtr.Zero) { Marshal.FreeHGlobal(flag); flag = IntPtr.Zero; }
                });
                NativeApiLog.Error(log, "Damage unavailable: " + failure);
                throw;
            }
        }

        internal static void Emit(Assembler a, ReadOnlySpan<Instruction> original, int site, ulong demand, ulong callback)
        {
            if (site == Pit)
            {
                // The Extender owns the subtraction and store. Observe before death dispatch.
                Phase(a, site, 1, demand, callback);
                var fatal = a.CreateLabel();
                a.test(eax, eax); a.jle(fatal);
                a.AddUnrestrictedJmp(original[1].NearBranchTarget);
                a.Label(ref fatal);
                a.AddInstruction(original[2]); a.AddInstruction(original[3]);
                return;
            }
            if (site == Heavy)
            {
                var lethal = a.CreateLabel();
                var regular = a.CreateLabel();
                a.cmp(ebx, r10d); a.jle(regular);
                // The callback can clear the signed-greater condition to route a rescued
                // victim through normal damage, even when its remaining HP exceed 20000.
                Phase(a, site, 0, demand, callback);
                a.jg(lethal);
                a.Label(ref regular);
                a.AddUnrestrictedJmp(original[1].NearBranchTarget);
                a.Label(ref lethal);
                a.AddInstruction(original[2]);
                return;
            }
            if (site == BuildingFire)
            {
                a.push(rax); a.mov(eax, 1);
                Phase(a, site, 0, demand, callback);
                a.sub(__word_ptr[rdx + 0x168], ax);
                // The following signed JGE must see current/max >= 490/500.
                // Compare exact cross-products, including when a one-HP object burns.
                var vanilla = a.CreateLabel();
                var compared = a.CreateLabel();
                a.mov(rax, demand + 4); a.cmp(__dword_ptr[rax], 0); a.je(vanilla);
                a.cmp(__word_ptr[rdx + 0x16A], 0); a.je(vanilla);
                a.push(rcx);
                a.movsx(eax, __word_ptr[rdx + 0x168]); a.imul(eax, eax, 50);
                a.movzx(ecx, __word_ptr[rdx + 0x16A]); a.imul(ecx, ecx, 49);
                a.cmp(eax, ecx); a.pop(rcx); a.jmp(compared);
                a.Label(ref vanilla); a.AddInstruction(original[1]);
                a.Label(ref compared); a.pop(rax);
                Phase(a, site, 1, demand, callback);
                return;
            }
            if (site == FireReset)
            {
                var store = a.CreateLabel();
                a.AddInstruction(original[0]); // RCX = current building slot * 0x32C
                a.pushfq();
                a.mov(rax, demand + 4); a.cmp(__dword_ptr[rax], 0);
                a.AddInstruction(original[1]); // MOV EAX,500 preserves flags
                a.je(store);
                a.cmp(__word_ptr[rcx + rbx + 0x16A], 0); a.je(store);
                a.movzx(eax, __word_ptr[rcx + rbx + 0x16A]);
                a.Label(ref store); a.popfq();
                a.AddInstruction(original[2]);
                return;
            }
            if (site == Launch)
            {
                // Relocate the sole internal branch explicitly. TEST EBX must feed the original JE.
                var done = a.CreateLabel();
                a.test(r13d, r13d); a.je(done); a.mov(__word_ptr[rsi + 0xBA], ax);
                a.Label(ref done); a.test(ebx, ebx);
                Phase(a, site, 0, demand, callback);
                return;
            }
            if (site == ShieldDone)
            {
                // Both shield branches meet before the sound call. Relocate its manager LEA.
                Phase(a, site, 1, demand, callback);
                a.AddInstruction(original[0]);
                a.mov(rcx, original[1].IPRelativeMemoryAddress);
                a.AddInstruction(original[2]);
                a.AddInstruction(original[3]);
                return;
            }
            if (site == FireShield)
            {
                for (int i = 0; i < original.Length - 1; i++) a.AddInstruction(original[i]);
                Phase(a, site, 0, demand, callback);
                a.AddInstruction(original[original.Length - 1]);
                Phase(a, site, 1, demand, callback);
                return;
            }
            // Area damage is shared across recipients. Keep the loop's original RSI.
            if (site == Area) a.push(rsi);
            Phase(a, site, 0, demand, callback);
            foreach (var instruction in original) a.AddInstruction(instruction);
            if (site == Area) a.pop(rsi);
            if (site != Shield) Phase(a, site, 1, demand, callback);
            if (site == Direct) ProtectBridge(a, demand);
        }

        // The displaced CMP and the blocked-hit callback already chose whether to skip
        // early bridge removal. Only clear ZF on a surviving gate. Never turn it back on.
        private static void ProtectBridge(Assembler a, ulong demand)
        {
            var done = a.CreateLabel();
            a.pushfq(); a.push(rax);
            a.mov(rax, demand);
            a.cmp(__dword_ptr[rax + Requests], 0); a.je(done);
            a.inc(__dword_ptr[rax + Entries]);
            a.test(__byte_ptr[rsp + 8], 0x40); a.je(done);
            a.cmp(__word_ptr[r15 + rbp + 0x12E], (int)eStructs.STRUCT_GATE_MAIN); a.jb(done);
            a.cmp(__word_ptr[r15 + rbp + 0x12E], (int)eStructs.STRUCT_GATE_INNER); a.ja(done);
            a.cmp(__word_ptr[r15 + rbp + 0x168], 0); a.jle(done);
            a.inc(__dword_ptr[rax + Protected]);
            a.and(__byte_ptr[rsp + 8], 0xBF);
            a.Label(ref done); a.pop(rax); a.popfq();
        }

        // Save flags and the entire integer frame. Pointer passed to managed code lives only
        // until this phase returns. Win64 saves XMM6-15. Preserve the remaining six here.
        private static void Phase(Assembler a, int site, int post, ulong demand, ulong callback)
        {
            var skip = a.CreateLabel();
            a.pushfq(); a.push(rax);
            a.mov(rax, demand); a.cmp(__dword_ptr[rax], 0); a.je(skip);
            a.push(rcx); a.push(rdx); a.push(rbx); a.push(rbp); a.push(rsi); a.push(rdi);
            a.push(r8); a.push(r9); a.push(r10); a.push(r11); a.push(r12); a.push(r13); a.push(r14); a.push(r15);
            a.mov(r8, rsp); a.and(rsp, -16); a.sub(rsp, 144); a.mov(__qword_ptr[rsp + 128], r8);
            a.movdqu(__xmmword_ptr[rsp + 32], xmm0); a.movdqu(__xmmword_ptr[rsp + 48], xmm1);
            a.movdqu(__xmmword_ptr[rsp + 64], xmm2); a.movdqu(__xmmword_ptr[rsp + 80], xmm3);
            a.movdqu(__xmmword_ptr[rsp + 96], xmm4); a.movdqu(__xmmword_ptr[rsp + 112], xmm5);
            a.mov(ecx, site); a.mov(edx, post); a.mov(rax, callback); a.call(rax);
            a.movdqu(xmm0, __xmmword_ptr[rsp + 32]); a.movdqu(xmm1, __xmmword_ptr[rsp + 48]);
            a.movdqu(xmm2, __xmmword_ptr[rsp + 64]); a.movdqu(xmm3, __xmmword_ptr[rsp + 80]);
            a.movdqu(xmm4, __xmmword_ptr[rsp + 96]); a.movdqu(xmm5, __xmmword_ptr[rsp + 112]);
            a.mov(rsp, __qword_ptr[rsp + 128]);
            a.pop(r15); a.pop(r14); a.pop(r13); a.pop(r12); a.pop(r11); a.pop(r10); a.pop(r9); a.pop(r8);
            a.pop(rdi); a.pop(rsi); a.pop(rbp); a.pop(rbx); a.pop(rdx); a.pop(rcx);
            a.Label(ref skip); a.pop(rax); a.popfq();
        }
    }
}
