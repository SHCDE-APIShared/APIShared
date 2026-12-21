using System;
using System.Runtime.InteropServices;
using RedBird.Abstractions.Hooks;
using RedBird.Abstractions.Hooks.Transaction;
using RedBird.X64.Hooks.Transaction;

namespace APIShared.NativeSites
{
    // One typed handle per entry. Keep native delegate types concrete for Mono interop.
    // No DynamicInvoke, native pointer exposure, reflection or argument arrays on dispatch.
    internal sealed partial class DetourSite
    {
        private object handle;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int IntCall(IntPtr pointer, int first, int second, int third);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void VoidCall(IntPtr pointer, int first);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int Int32PointerInt32Call(IntPtr pointer, int first);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void VoidPointerTwoInt32Call(IntPtr pointer, int first, int second);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int Int32PointerTwoInt32Call(IntPtr pointer, int first, int second);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void VoidPointerCall(IntPtr pointer);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void NoArgumentsCall();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void VoidPointerThreeInt32Call(IntPtr pointer, int first, int second, int third);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void VoidPointerTwoInt32ByteCall(IntPtr pointer, int first, int second, byte third);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate byte BytePointerInt32ByteCall(IntPtr pointer, int first, byte second);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate byte BytePointerInt32Call(IntPtr pointer, int first);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void VoidThreeInt32Call(int first, int second, int third);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void VoidPointerTwoInt32TwoPointersCall(IntPtr pointer, int first, int second, IntPtr thirdPointer, IntPtr fourthPointer);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate long Int64PointerInt32TwoUInt32Int32Call(IntPtr pointer, int first, uint second, uint third, int fourth);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void VoidPointerTwoInt32Int16Int32Call(IntPtr pointer, int first, int second, short third, int fourth);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int Int32PointerFourInt32Call(IntPtr pointer, int first, int second, int third, int fourth);

        internal void Prepare(HookTransaction pending)
        {
            var location = HookTarget.FromAddress(unchecked((ulong)address.ToInt64()));
            switch (Target.Signature)
            {
                case DetourSignature.Int32PointerThreeInt32:
                    Add<IntCall>(InvokeIntCall);
                    break;
                case DetourSignature.VoidPointerInt32:
                    Add<VoidCall>(InvokeVoidCall);
                    break;
                case DetourSignature.Int32PointerInt32:
                    Add<Int32PointerInt32Call>(InvokeInt32PointerInt32Call);
                    break;
                case DetourSignature.VoidPointerTwoInt32:
                    Add<VoidPointerTwoInt32Call>(InvokeVoidPointerTwoInt32Call);
                    break;
                case DetourSignature.Int32PointerTwoInt32:
                    Add<Int32PointerTwoInt32Call>(InvokeInt32PointerTwoInt32Call);
                    break;
                case DetourSignature.VoidPointer:
                    Add<VoidPointerCall>(InvokeVoidPointerCall);
                    break;
                case DetourSignature.Void:
                    Add<NoArgumentsCall>(InvokeNoArgumentsCall);
                    break;
                case DetourSignature.VoidPointerThreeInt32:
                    Add<VoidPointerThreeInt32Call>(InvokeVoidPointerThreeInt32Call);
                    break;
                case DetourSignature.VoidPointerTwoInt32Byte:
                    Add<VoidPointerTwoInt32ByteCall>(InvokeVoidPointerTwoInt32ByteCall);
                    break;
                case DetourSignature.BytePointerInt32Byte:
                    Add<BytePointerInt32ByteCall>(InvokeBytePointerInt32ByteCall);
                    break;
                case DetourSignature.BytePointerInt32:
                    Add<BytePointerInt32Call>(InvokeBytePointerInt32Call);
                    break;
                case DetourSignature.VoidThreeInt32:
                    Add<VoidThreeInt32Call>(InvokeVoidThreeInt32Call);
                    break;
                case DetourSignature.VoidPointerTwoInt32TwoPointers:
                    Add<VoidPointerTwoInt32TwoPointersCall>(InvokeVoidPointerTwoInt32TwoPointersCall);
                    break;
                case DetourSignature.Int64PointerInt32TwoUInt32Int32:
                    Add<Int64PointerInt32TwoUInt32Int32Call>(InvokeInt64PointerInt32TwoUInt32Int32Call);
                    break;
                case DetourSignature.VoidPointerTwoInt32Int16Int32:
                    Add<VoidPointerTwoInt32Int16Int32Call>(InvokeVoidPointerTwoInt32Int16Int32Call);
                    break;
                case DetourSignature.Int32PointerFourInt32:
                    Add<Int32PointerFourInt32Call>(InvokeInt32PointerFourInt32Call);
                    break;
                default: throw new InvalidOperationException("Unknown detour signature.");
            }

            void Add<T>(T callback) where T : Delegate
            {
                var typed = new DetourHandle<T>();
                handle = typed;
                pending.AddDetour(typed, location, callback);
            }
        }

        internal void Validate(bool installed)
        {
            switch (handle)
            {
                case DetourHandle<IntCall> typed: Check(typed); break;
                case DetourHandle<VoidCall> typed: Check(typed); break;
                case DetourHandle<Int32PointerInt32Call> typed: Check(typed); break;
                case DetourHandle<VoidPointerTwoInt32Call> typed: Check(typed); break;
                case DetourHandle<Int32PointerTwoInt32Call> typed: Check(typed); break;
                case DetourHandle<VoidPointerCall> typed: Check(typed); break;
                case DetourHandle<NoArgumentsCall> typed: Check(typed); break;
                case DetourHandle<VoidPointerThreeInt32Call> typed: Check(typed); break;
                case DetourHandle<VoidPointerTwoInt32ByteCall> typed: Check(typed); break;
                case DetourHandle<BytePointerInt32ByteCall> typed: Check(typed); break;
                case DetourHandle<BytePointerInt32Call> typed: Check(typed); break;
                case DetourHandle<VoidThreeInt32Call> typed: Check(typed); break;
                case DetourHandle<VoidPointerTwoInt32TwoPointersCall> typed: Check(typed); break;
                case DetourHandle<Int64PointerInt32TwoUInt32Int32Call> typed: Check(typed); break;
                case DetourHandle<VoidPointerTwoInt32Int16Int32Call> typed: Check(typed); break;
                case DetourHandle<Int32PointerFourInt32Call> typed: Check(typed); break;
                default: throw new InvalidOperationException("Missing prepared handle.");
            }

            void Check<T>(DetourHandle<T> typed) where T : Delegate
            {
                if (!typed.Success) throw new InvalidOperationException("Missing prepared handle.");
                NativeIndirectEntry.Validate(typed.Hook, address, Target.Bytes, Target.Bytes.Length, installed);
            }
        }

        private int InvokeIntCall(IntPtr pointer, int first, int second, int third) =>
            (int)Dispatch(new Invocation { Pointer = pointer, First = first, Second = second, Third = third }, 3);

        private void InvokeVoidCall(IntPtr pointer, int first) =>
            Dispatch(new Invocation { Pointer = pointer, First = first }, 1);

        private int InvokeInt32PointerInt32Call(IntPtr pointer, int first) =>
            (int)Dispatch(new Invocation { Pointer = pointer, First = first }, 1);

        private void InvokeVoidPointerTwoInt32Call(IntPtr pointer, int first, int second) =>
            Dispatch(new Invocation { Pointer = pointer, First = first, Second = second }, 2);

        private int InvokeInt32PointerTwoInt32Call(IntPtr pointer, int first, int second) =>
            (int)Dispatch(new Invocation { Pointer = pointer, First = first, Second = second }, 2);

        private void InvokeVoidPointerCall(IntPtr pointer) =>
            Dispatch(new Invocation { Pointer = pointer }, 0);

        private void InvokeNoArgumentsCall() =>
            Dispatch(new Invocation(), 0);

        private void InvokeVoidPointerThreeInt32Call(IntPtr pointer, int first, int second, int third) =>
            Dispatch(new Invocation { Pointer = pointer, First = first, Second = second, Third = third }, 3);

        private void InvokeVoidPointerTwoInt32ByteCall(IntPtr pointer, int first, int second, byte third) =>
            Dispatch(new Invocation { Pointer = pointer, First = first, Second = second, Third = third }, 3);

        private byte InvokeBytePointerInt32ByteCall(IntPtr pointer, int first, byte second) =>
            (byte)Dispatch(new Invocation { Pointer = pointer, First = first, Second = second }, 2);

        private byte InvokeBytePointerInt32Call(IntPtr pointer, int first) =>
            (byte)Dispatch(new Invocation { Pointer = pointer, First = first }, 1);

        private void InvokeVoidThreeInt32Call(int first, int second, int third) =>
            Dispatch(new Invocation { First = first, Second = second, Third = third }, 3);

        private void InvokeVoidPointerTwoInt32TwoPointersCall(IntPtr pointer, int first, int second, IntPtr thirdPointer, IntPtr fourthPointer) =>
            Dispatch(new Invocation { Pointer = pointer, First = first, Second = second, ThirdPointer = thirdPointer, FourthPointer = fourthPointer }, 2);

        private long InvokeInt64PointerInt32TwoUInt32Int32Call(IntPtr pointer, int first, uint second, uint third, int fourth) =>
            Dispatch(new Invocation { Pointer = pointer, First = first, Second = second, Third = third, Fourth = fourth }, 4);

        private void InvokeVoidPointerTwoInt32Int16Int32Call(IntPtr pointer, int first, int second, short third, int fourth) =>
            Dispatch(new Invocation { Pointer = pointer, First = first, Second = second, Third = third, Fourth = fourth }, 4);

        private int InvokeInt32PointerFourInt32Call(IntPtr pointer, int first, int second, int third, int fourth) =>
            (int)Dispatch(new Invocation { Pointer = pointer, First = first, Second = second, Third = third, Fourth = fourth }, 4);

        private long Original(ref Invocation data)
        {
            switch (Target.Signature)
            {
                case DetourSignature.Int32PointerThreeInt32:
                    return ((DetourHandle<IntCall>)handle).Original(data.Pointer, (int)data.First, (int)data.Second, (int)data.Third);
                case DetourSignature.VoidPointerInt32:
                    ((DetourHandle<VoidCall>)handle).Original(data.Pointer, (int)data.First);
                    return 0;
                case DetourSignature.Int32PointerInt32:
                    return ((DetourHandle<Int32PointerInt32Call>)handle).Original(data.Pointer, (int)data.First);
                case DetourSignature.VoidPointerTwoInt32:
                    ((DetourHandle<VoidPointerTwoInt32Call>)handle).Original(data.Pointer, (int)data.First, (int)data.Second);
                    return 0;
                case DetourSignature.Int32PointerTwoInt32:
                    return ((DetourHandle<Int32PointerTwoInt32Call>)handle).Original(data.Pointer, (int)data.First, (int)data.Second);
                case DetourSignature.VoidPointer:
                    ((DetourHandle<VoidPointerCall>)handle).Original(data.Pointer);
                    return 0;
                case DetourSignature.Void:
                    ((DetourHandle<NoArgumentsCall>)handle).Original();
                    return 0;
                case DetourSignature.VoidPointerThreeInt32:
                    ((DetourHandle<VoidPointerThreeInt32Call>)handle).Original(data.Pointer, (int)data.First, (int)data.Second, (int)data.Third);
                    return 0;
                case DetourSignature.VoidPointerTwoInt32Byte:
                    ((DetourHandle<VoidPointerTwoInt32ByteCall>)handle).Original(data.Pointer, (int)data.First, (int)data.Second, (byte)data.Third);
                    return 0;
                case DetourSignature.BytePointerInt32Byte:
                    return ((DetourHandle<BytePointerInt32ByteCall>)handle).Original(data.Pointer, (int)data.First, (byte)data.Second);
                case DetourSignature.BytePointerInt32:
                    return ((DetourHandle<BytePointerInt32Call>)handle).Original(data.Pointer, (int)data.First);
                case DetourSignature.VoidThreeInt32:
                    ((DetourHandle<VoidThreeInt32Call>)handle).Original((int)data.First, (int)data.Second, (int)data.Third);
                    return 0;
                case DetourSignature.VoidPointerTwoInt32TwoPointers:
                    ((DetourHandle<VoidPointerTwoInt32TwoPointersCall>)handle).Original(data.Pointer, (int)data.First, (int)data.Second, data.ThirdPointer, data.FourthPointer);
                    return 0;
                case DetourSignature.Int64PointerInt32TwoUInt32Int32:
                    return ((DetourHandle<Int64PointerInt32TwoUInt32Int32Call>)handle).Original(data.Pointer, (int)data.First, (uint)data.Second, (uint)data.Third, (int)data.Fourth);
                case DetourSignature.VoidPointerTwoInt32Int16Int32:
                    ((DetourHandle<VoidPointerTwoInt32Int16Int32Call>)handle).Original(data.Pointer, (int)data.First, (int)data.Second, (short)data.Third, (int)data.Fourth);
                    return 0;
                case DetourSignature.Int32PointerFourInt32:
                    return ((DetourHandle<Int32PointerFourInt32Call>)handle).Original(data.Pointer, (int)data.First, (int)data.Second, (int)data.Third, (int)data.Fourth);
                default: throw new InvalidOperationException("Unknown detour signature.");
            }
        }
    }
}
