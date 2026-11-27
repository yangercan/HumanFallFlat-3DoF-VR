using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;

namespace HFFVR.VR
{
    /// <summary>
    /// Direct3D 11 compatibility layer for Unity 2017.4 (x86) + OpenComposite + Virtual Desktop OpenXR (VDXR):
    /// 1. Enables ID3D10Multithread::SetMultithreadProtected(true) on Unity's ID3D11Device so OpenComposite
    ///    session restarts (e.g. MaybeRestartForInputs on the main thread) do not race with Unity's
    ///    GfxDeviceWorker render thread inside nvwgf2um.dll.
    /// 2. Installs a pure native x86 stdcall hook on ID3D11Device::CreateShaderResourceView (vtable slot 7)
    ///    that supplies an explicit sRGB/concrete D3D11_SHADER_RESOURCE_VIEW_DESC when pDesc == NULL and
    ///    pResource is a typeless Texture2D (such as Unity's DXGI_FORMAT_R8G8B8A8_TYPELESS VR eye textures).
    ///    This prevents OpenComposite's invertUsingShaders=true path from failing CreateShaderResourceView
    ///    with E_INVALIDARG (0x80070057), allowing Y-flip in shaders so VDXR never sees negative extent.height
    ///    (XR_ERROR_SWAPCHAIN_RECT_INVALID).
    /// Because the vtable hook is pure native x86 machine code with no managed callbacks, it cannot attach
    /// foreign native threads to Mono or deadlock with Boehm GC stop-the-world pauses.
    /// </summary>
    public static unsafe class D3D11VRCompat
    {
        private const uint MEM_COMMIT = 0x1000;
        private const uint MEM_RESERVE = 0x2000;
        private const uint PAGE_READWRITE = 0x04;
        private const uint PAGE_EXECUTE_READWRITE = 0x40;

        // Shared unmanaged page offsets (4096-byte page allocated via VirtualAlloc)
        private const int OffOrigCreateSrv = 0x400;
        private const int OffInterceptCount = 0x404;
        private const int OffLastSrcFormat = 0x408;
        private const int OffLastConcreteFormat = 0x40C;
        private const int OffLastSampleCount = 0x410;
        private const int OffLastWidth = 0x414;
        private const int OffLastHeight = 0x418;
        private const int OffLastHResult = 0x41C;
        private const int OffLastArraySize = 0x420;
        private const int OffLastMipLevels = 0x424;

        private static readonly Guid IID_ID3D10Multithread = new Guid("9B7E4E00-342C-4106-A19F-4F2704F689F0");

        private static bool _attempted;
        private static bool _multithreadProtected;
        private static bool _srvHookInstalled;
        private static IntPtr _stubPage;
        private static int _lastLoggedInterceptCount;

        public static bool IsMultithreadProtected => _multithreadProtected;
        public static bool IsSrvHookInstalled => _srvHookInstalled;

        public static int InterceptCount =>
            _stubPage != IntPtr.Zero ? Marshal.ReadInt32(_stubPage, OffInterceptCount) : 0;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualAlloc(
            IntPtr lpAddress,
            UIntPtr dwSize,
            uint flAllocationType,
            uint flProtect);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool VirtualProtect(
            IntPtr lpAddress,
            UIntPtr dwSize,
            uint flNewProtect,
            out uint lpflOldProtect);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FlushInstructionCache(
            IntPtr hProcess,
            IntPtr lpBaseAddress,
            UIntPtr dwSize);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int QueryInterfaceDelegate(IntPtr self, ref Guid riid, out IntPtr ppvObject);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate uint ReleaseDelegate(IntPtr self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void GetDeviceDelegate(IntPtr deviceChild, out IntPtr ppDevice);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate uint GetCreationFlagsDelegate(IntPtr device);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void GetImmediateContextDelegate(IntPtr device, out IntPtr ppImmediateContext);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetMultithreadProtectedDelegate(IntPtr multithread, int bMTProtect);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetMultithreadProtectedDelegate(IntPtr multithread);

        public static void Install(ManualLogSource log)
        {
            if (_attempted)
            {
                return;
            }
            _attempted = true;

            if (IntPtr.Size != 4)
            {
                log?.LogWarning($"D3D11VRCompat skipped: expected x86 (4-byte pointers), got {IntPtr.Size}.");
                return;
            }

            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11)
            {
                log?.LogInfo($"D3D11VRCompat skipped: graphicsDeviceType={SystemInfo.graphicsDeviceType}.");
                return;
            }

            Texture2D dummy = null;
            IntPtr devicePtr = IntPtr.Zero;
            try
            {
                dummy = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                dummy.Apply(false, true);

                IntPtr nativeTex = dummy.GetNativeTexturePtr();
                if (nativeTex == IntPtr.Zero)
                {
                    log?.LogWarning("D3D11VRCompat: dummy Texture2D.GetNativeTexturePtr() returned null.");
                    return;
                }

                // ID3D11DeviceChild::GetDevice is vtable slot 3 on both ID3D11ShaderResourceView and ID3D11Texture2D.
                IntPtr* texVtbl = *(IntPtr**)nativeTex;
                var getDevice = (GetDeviceDelegate)Marshal.GetDelegateForFunctionPointer(texVtbl[3], typeof(GetDeviceDelegate));
                getDevice(nativeTex, out devicePtr);

                if (devicePtr == IntPtr.Zero)
                {
                    log?.LogWarning("D3D11VRCompat: ID3D11DeviceChild::GetDevice returned null.");
                    return;
                }

                EnableMultithreadProtection(devicePtr, log);
                InstallCreateSrvTypelessHook(devicePtr, log);
            }
            catch (Exception ex)
            {
                log?.LogError($"D3D11VRCompat.Install failed: {ex}");
            }
            finally
            {
                if (devicePtr != IntPtr.Zero)
                {
                    ReleaseCom(devicePtr);
                }
                if (dummy != null)
                {
                    UnityEngine.Object.Destroy(dummy);
                }
            }
        }

        public static void LogDiagnosticsIfUpdated(ManualLogSource log)
        {
            if (!_srvHookInstalled || _stubPage == IntPtr.Zero || log == null)
            {
                return;
            }

            int count = Marshal.ReadInt32(_stubPage, OffInterceptCount);
            if (count <= 0 || _lastLoggedInterceptCount > 0)
            {
                return;
            }

            _lastLoggedInterceptCount = count;
            uint srcFmt = unchecked((uint)Marshal.ReadInt32(_stubPage, OffLastSrcFormat));
            uint concFmt = unchecked((uint)Marshal.ReadInt32(_stubPage, OffLastConcreteFormat));
            uint samples = unchecked((uint)Marshal.ReadInt32(_stubPage, OffLastSampleCount));
            uint width = unchecked((uint)Marshal.ReadInt32(_stubPage, OffLastWidth));
            uint height = unchecked((uint)Marshal.ReadInt32(_stubPage, OffLastHeight));
            int hr = Marshal.ReadInt32(_stubPage, OffLastHResult);
            uint arraySize = unchecked((uint)Marshal.ReadInt32(_stubPage, OffLastArraySize));
            uint mipLevels = unchecked((uint)Marshal.ReadInt32(_stubPage, OffLastMipLevels));

            log.LogInfo(
                $"D3D11 typeless SRV fix active (hits={count}, format={srcFmt}->{concFmt}, " +
                $"size={width}x{height}, samples={samples}, array={arraySize}, mips={mipLevels}, hr=0x{hr:X8}).");

            if (samples > 1)
            {
                log.LogWarning(
                    $"D3D11 typeless SRV received MSAA texture (SampleCount={samples}); " +
                    "OpenComposite invertUsingShaders expects SampleCount=1.");
            }
            if (hr != 0)
            {
                log.LogWarning($"D3D11 typeless SRV fix CreateShaderResourceView returned HRESULT 0x{hr:X8}.");
            }
        }

        private static void EnableMultithreadProtection(IntPtr devicePtr, ManualLogSource log)
        {
            const uint D3D11_CREATE_DEVICE_SINGLETHREADED = 0x1;

            uint creationFlags = 0;
            try
            {
                // ID3D11Device::GetCreationFlags is vtable slot 38.
                IntPtr* devVtbl = *(IntPtr**)devicePtr;
                var getFlags = (GetCreationFlagsDelegate)Marshal.GetDelegateForFunctionPointer(
                    devVtbl[38],
                    typeof(GetCreationFlagsDelegate));
                creationFlags = getFlags(devicePtr);
            }
            catch (Exception ex)
            {
                log?.LogWarning($"D3D11VRCompat: ID3D11Device::GetCreationFlags failed: {ex.Message}");
            }

            if ((creationFlags & D3D11_CREATE_DEVICE_SINGLETHREADED) != 0)
            {
                log?.LogWarning(
                    $"D3D11VRCompat: Unity created ID3D11Device with D3D11_CREATE_DEVICE_SINGLETHREADED (flags=0x{creationFlags:X}); " +
                    "ID3D10Multithread cannot be enabled. Run HFFVR.Patcher --patch (or pass -force-d3d11-no-singlethreaded).");
            }

            int devPrev = -1;
            int devNow = -1;
            int ctxPrev = -1;
            int ctxNow = -1;
            int devHr = TryEnableMultithreadOnObject(devicePtr, out devPrev, out devNow);
            if (devHr == 0 && devNow != 0)
            {
                _multithreadProtected = true;
            }

            // Also verify/enable on the immediate context (ID3D11Device::GetImmediateContext is vtable slot 40).
            int ctxHr = -1;
            IntPtr ctxPtr = IntPtr.Zero;
            try
            {
                IntPtr* devVtbl = *(IntPtr**)devicePtr;
                var getCtx = (GetImmediateContextDelegate)Marshal.GetDelegateForFunctionPointer(
                    devVtbl[40],
                    typeof(GetImmediateContextDelegate));
                getCtx(devicePtr, out ctxPtr);
                if (ctxPtr != IntPtr.Zero)
                {
                    ctxHr = TryEnableMultithreadOnObject(ctxPtr, out ctxPrev, out ctxNow);
                    if (ctxHr == 0 && ctxNow != 0)
                    {
                        _multithreadProtected = true;
                    }
                }
            }
            catch (Exception ex)
            {
                log?.LogWarning($"D3D11VRCompat: immediate context multithread check failed: {ex.Message}");
            }
            finally
            {
                if (ctxPtr != IntPtr.Zero)
                {
                    ReleaseCom(ctxPtr);
                }
            }

            if (_multithreadProtected)
            {
                log?.LogInfo(
                    $"D3D11VRCompat: ID3D10Multithread protection enabled " +
                    $"(flags=0x{creationFlags:X}, dev: {devPrev}->{devNow} hr=0x{devHr:X8}, ctx: {ctxPrev}->{ctxNow} hr=0x{ctxHr:X8}).");
            }
            else
            {
                log?.LogWarning(
                    $"D3D11VRCompat: failed to confirm ID3D10Multithread protection " +
                    $"(flags=0x{creationFlags:X}, dev: {devPrev}->{devNow} hr=0x{devHr:X8}, ctx: {ctxPrev}->{ctxNow} hr=0x{ctxHr:X8}).");
            }
        }

        private static int TryEnableMultithreadOnObject(IntPtr comObj, out int prev, out int now)
        {
            prev = -1;
            now = -1;
            IntPtr mtPtr = IntPtr.Zero;
            try
            {
                IntPtr* vtbl = *(IntPtr**)comObj;
                var qi = (QueryInterfaceDelegate)Marshal.GetDelegateForFunctionPointer(vtbl[0], typeof(QueryInterfaceDelegate));
                Guid iid = IID_ID3D10Multithread;
                int hr = qi(comObj, ref iid, out mtPtr);
                if (hr != 0 || mtPtr == IntPtr.Zero)
                {
                    return hr;
                }

                // ID3D10Multithread: [0..2]=IUnknown, [3]=Enter, [4]=Leave, [5]=SetMultithreadProtected, [6]=GetMultithreadProtected
                IntPtr* mtVtbl = *(IntPtr**)mtPtr;
                var setMt = (SetMultithreadProtectedDelegate)Marshal.GetDelegateForFunctionPointer(
                    mtVtbl[5],
                    typeof(SetMultithreadProtectedDelegate));
                var getMt = (GetMultithreadProtectedDelegate)Marshal.GetDelegateForFunctionPointer(
                    mtVtbl[6],
                    typeof(GetMultithreadProtectedDelegate));

                prev = setMt(mtPtr, 1);
                now = getMt(mtPtr);
                return 0;
            }
            finally
            {
                if (mtPtr != IntPtr.Zero)
                {
                    ReleaseCom(mtPtr);
                }
            }
        }

        private static void InstallCreateSrvTypelessHook(IntPtr devicePtr, ManualLogSource log)
        {
            IntPtr* devVtbl = *(IntPtr**)devicePtr;
            IntPtr slotAddr = (IntPtr)(devVtbl + 7);
            IntPtr origCreateSrv = devVtbl[7];

            if (origCreateSrv == IntPtr.Zero)
            {
                log?.LogWarning("D3D11VRCompat: ID3D11Device::CreateShaderResourceView vtable slot 7 is null.");
                return;
            }

            IntPtr page = VirtualAlloc(IntPtr.Zero, (UIntPtr)4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
            if (page == IntPtr.Zero)
            {
                log?.LogWarning($"D3D11VRCompat: VirtualAlloc failed (Win32 error {Marshal.GetLastWin32Error()}).");
                return;
            }

            Marshal.WriteIntPtr(page, OffOrigCreateSrv, origCreateSrv);
            Marshal.WriteInt32(page, OffInterceptCount, 0);

            byte[] code = BuildX86CreateSrvStub(page);
            if (code.Length > OffOrigCreateSrv)
            {
                log?.LogError($"D3D11VRCompat: generated stub ({code.Length} bytes) exceeded code window ({OffOrigCreateSrv}).");
                return;
            }

            Marshal.Copy(code, 0, page, code.Length);
            FlushInstructionCache(GetCurrentProcess(), page, (UIntPtr)code.Length);

            if (!VirtualProtect(slotAddr, (UIntPtr)IntPtr.Size, PAGE_READWRITE, out uint oldProtect))
            {
                log?.LogWarning($"D3D11VRCompat: VirtualProtect on ID3D11Device vtable[7] failed (Win32 error {Marshal.GetLastWin32Error()}).");
                return;
            }

            try
            {
                // Atomically swap vtable[7] to point to our pure-native x86 stub.
                Interlocked.Exchange(ref *(int*)slotAddr, page.ToInt32());
            }
            finally
            {
                VirtualProtect(slotAddr, (UIntPtr)IntPtr.Size, oldProtect, out _);
            }

            _stubPage = page;
            _srvHookInstalled = true;
            log?.LogInfo(
                $"D3D11VRCompat: installed native x86 CreateShaderResourceView typeless-format hook " +
                $"(slot=0x{slotAddr.ToInt32():X8}, orig=0x{origCreateSrv.ToInt32():X8}, stub=0x{page.ToInt32():X8}, len={code.Length}B).");
        }

        private static byte[] BuildX86CreateSrvStub(IntPtr pageBase)
        {
            uint addrOrigPtr = unchecked((uint)(pageBase.ToInt32() + OffOrigCreateSrv));
            uint addrCount = unchecked((uint)(pageBase.ToInt32() + OffInterceptCount));
            uint addrLastSrcFmt = unchecked((uint)(pageBase.ToInt32() + OffLastSrcFormat));
            uint addrLastConcFmt = unchecked((uint)(pageBase.ToInt32() + OffLastConcreteFormat));
            uint addrLastSamples = unchecked((uint)(pageBase.ToInt32() + OffLastSampleCount));
            uint addrLastWidth = unchecked((uint)(pageBase.ToInt32() + OffLastWidth));
            uint addrLastHeight = unchecked((uint)(pageBase.ToInt32() + OffLastHeight));
            uint addrLastHr = unchecked((uint)(pageBase.ToInt32() + OffLastHResult));
            uint addrLastArray = unchecked((uint)(pageBase.ToInt32() + OffLastArraySize));
            uint addrLastMips = unchecked((uint)(pageBase.ToInt32() + OffLastMipLevels));

            var asm = new X86Emitter();

            // Fast path (before touching any register or stack frame):
            // [esp+4]=device, [esp+8]=pResource, [esp+12]=pDesc, [esp+16]=ppSRView
            asm.Emit(0x83, 0x7C, 0x24, 0x0C, 0x00); // cmp dword ptr [esp+12], 0  (pDesc == NULL?)
            asm.Jne32("fast_forward");
            asm.Emit(0x83, 0x7C, 0x24, 0x08, 0x00); // cmp dword ptr [esp+8], 0   (pResource != NULL?)
            asm.Jne32("slow_path");

            asm.Label("fast_forward");
            asm.Emit(0xFF, 0x25);                   // jmp dword ptr [addrOrigPtr]
            asm.EmitU32(addrOrigPtr);

            // Slow path: pDesc == NULL && pResource != NULL
            // Preserves all callee-saved registers (uses only EAX, ECX, EDX).
            asm.Label("slow_path");
            asm.Emit(0x55);                         // push ebp
            asm.Emit(0x89, 0xE5);                   // mov ebp, esp
            asm.Emit(0x83, 0xEC, 0x4C);             // sub esp, 76
            // Local stack frame:
            //   [ebp - 4]  = int dim
            //   [ebp - 48] = D3D11_TEXTURE2D_DESC (44 bytes):
            //     -48: Width, -44: Height, -40: MipLevels, -36: ArraySize, -32: Format, -28: SampleCount
            //   [ebp - 72] = D3D11_SHADER_RESOURCE_VIEW_DESC (24 bytes):
            //     -72: Format, -68: ViewDimension, -64: Param0, -60: Param1, -56: Param2, -52: Param3

            // 1. pResource->GetType(&dim)  (ID3D11Resource vtable[7], offset 0x1C)
            asm.Emit(0xC7, 0x45, 0xFC, 0x00, 0x00, 0x00, 0x00); // mov dword ptr [ebp-4], 0
            asm.Emit(0x8D, 0x45, 0xFC);             // lea eax, [ebp-4]
            asm.Emit(0x50);                         // push eax (&dim)
            asm.Emit(0x8B, 0x4D, 0x0C);             // mov ecx, [ebp+12] (pResource)
            asm.Emit(0x51);                         // push ecx (this)
            asm.Emit(0x8B, 0x01);                   // mov eax, [ecx] (vtable)
            asm.Emit(0xFF, 0x50, 0x1C);             // call dword ptr [eax+28] (GetType)

            // Check dim == 3 (D3D11_RESOURCE_DIMENSION_TEXTURE2D)
            asm.Emit(0x83, 0x7D, 0xFC, 0x03);       // cmp dword ptr [ebp-4], 3
            asm.Jne32("call_orig_null");

            // 2. ((ID3D11Texture2D*)pResource)->GetDesc(&texDesc) (ID3D11Texture2D vtable[10], offset 0x28)
            asm.Emit(0x8D, 0x45, 0xD0);             // lea eax, [ebp-48]
            asm.Emit(0x50);                         // push eax (&texDesc)
            asm.Emit(0x8B, 0x4D, 0x0C);             // mov ecx, [ebp+12] (pResource)
            asm.Emit(0x51);                         // push ecx (this)
            asm.Emit(0x8B, 0x01);                   // mov eax, [ecx] (vtable)
            asm.Emit(0xFF, 0x50, 0x28);             // call dword ptr [eax+40] (GetDesc)

            // 3. Map typeless DXGI_FORMAT -> concrete SRV DXGI_FORMAT (EAX=srcFmt, EDX=concreteFmt)
            asm.Emit(0x8B, 0x45, 0xE0);             // mov eax, [ebp-32] (texDesc.Format)

            // 27 (R8G8B8A8_TYPELESS) -> 29 (R8G8B8A8_UNORM_SRGB, matches OpenComposite sRGB swapchain RTV)
            asm.Emit(0x83, 0xF8, 27);               // cmp eax, 27
            asm.Jne32("check_90");
            asm.Emit(0xBA);
            asm.EmitU32(29);                        // mov edx, 29
            asm.Jmp32("build_desc");

            // 90 (B8G8R8A8_TYPELESS) -> 91 (B8G8R8A8_UNORM_SRGB)
            asm.Label("check_90");
            asm.Emit(0x83, 0xF8, 90);               // cmp eax, 90
            asm.Jne32("check_92");
            asm.Emit(0xBA);
            asm.EmitU32(91);                        // mov edx, 91
            asm.Jmp32("build_desc");

            // 92 (B8G8R8X8_TYPELESS) -> 93 (B8G8R8X8_UNORM_SRGB)
            asm.Label("check_92");
            asm.Emit(0x83, 0xF8, 92);               // cmp eax, 92
            asm.Jne32("check_9");
            asm.Emit(0xBA);
            asm.EmitU32(93);                        // mov edx, 93
            asm.Jmp32("build_desc");

            // 9 (R16G16B16A16_TYPELESS) -> 10 (R16G16B16A16_FLOAT)
            asm.Label("check_9");
            asm.Emit(0x83, 0xF8, 9);                // cmp eax, 9
            asm.Jne32("check_23");
            asm.Emit(0xBA);
            asm.EmitU32(10);                        // mov edx, 10
            asm.Jmp32("build_desc");

            // 23 (R10G10B10A2_TYPELESS) -> 24 (R10G10B10A2_UNORM)
            asm.Label("check_23");
            asm.Emit(0x83, 0xF8, 23);               // cmp eax, 23
            asm.Jne32("call_orig_null");
            asm.Emit(0xBA);
            asm.EmitU32(24);                        // mov edx, 24

            // 4. Populate D3D11_SHADER_RESOURCE_VIEW_DESC at [ebp-72]
            asm.Label("build_desc");
            asm.Emit(0x89, 0x55, 0xB8);                         // mov [ebp-72], edx (Format)
            asm.Emit(0xC7, 0x45, 0xC0, 0x00, 0x00, 0x00, 0x00); // mov dword ptr [ebp-64], 0 (Param0)
            asm.Emit(0xC7, 0x45, 0xC4, 0x00, 0x00, 0x00, 0x00); // mov dword ptr [ebp-60], 0 (Param1)
            asm.Emit(0xC7, 0x45, 0xC8, 0x00, 0x00, 0x00, 0x00); // mov dword ptr [ebp-56], 0 (Param2)
            asm.Emit(0xC7, 0x45, 0xCC, 0x00, 0x00, 0x00, 0x00); // mov dword ptr [ebp-52], 0 (Param3)

            // Branch on SampleCount > 1
            asm.Emit(0x83, 0x7D, 0xE4, 0x01);       // cmp dword ptr [ebp-28], 1
            asm.Ja32("is_msaa");

            // Non-MSAA: MipLevels = texDesc.MipLevels (or -1 if 0)
            asm.Emit(0x8B, 0x4D, 0xD8);             // mov ecx, [ebp-40] (MipLevels)
            asm.Emit(0x85, 0xC9);                   // test ecx, ecx
            asm.Jne32("mips_ok");
            asm.Emit(0xB9, 0xFF, 0xFF, 0xFF, 0xFF); // mov ecx, -1
            asm.Label("mips_ok");
            asm.Emit(0x89, 0x4D, 0xC4);             // mov [ebp-60], ecx (Texture2D.MipLevels)

            // Branch on ArraySize > 1
            asm.Emit(0x83, 0x7D, 0xDC, 0x01);       // cmp dword ptr [ebp-36], 1
            asm.Ja32("is_tex2d_array");

            // D3D11_SRV_DIMENSION_TEXTURE2D = 4
            asm.Emit(0xC7, 0x45, 0xBC, 0x04, 0x00, 0x00, 0x00);
            asm.Jmp32("invoke_with_desc");

            // D3D11_SRV_DIMENSION_TEXTURE2DARRAY = 5
            asm.Label("is_tex2d_array");
            asm.Emit(0xC7, 0x45, 0xBC, 0x05, 0x00, 0x00, 0x00);
            asm.Emit(0x8B, 0x4D, 0xDC);             // mov ecx, [ebp-36] (ArraySize)
            asm.Emit(0x89, 0x4D, 0xCC);             // mov [ebp-52], ecx (Param3 = ArraySize)
            asm.Jmp32("invoke_with_desc");

            // MSAA: branch on ArraySize > 1
            asm.Label("is_msaa");
            asm.Emit(0x83, 0x7D, 0xDC, 0x01);       // cmp dword ptr [ebp-36], 1
            asm.Ja32("is_tex2dms_array");

            // D3D11_SRV_DIMENSION_TEXTURE2DMS = 6
            asm.Emit(0xC7, 0x45, 0xBC, 0x06, 0x00, 0x00, 0x00);
            asm.Jmp32("invoke_with_desc");

            // D3D11_SRV_DIMENSION_TEXTURE2DMSARRAY = 7
            asm.Label("is_tex2dms_array");
            asm.Emit(0xC7, 0x45, 0xBC, 0x07, 0x00, 0x00, 0x00);
            asm.Emit(0x8B, 0x4D, 0xDC);             // mov ecx, [ebp-36] (ArraySize)
            asm.Emit(0x89, 0x4D, 0xC4);             // mov [ebp-60], ecx (Param1 = ArraySize)

            // 5. Record diagnostics and invoke original CreateShaderResourceView with &srvDesc
            asm.Label("invoke_with_desc");
            asm.Emit(0xA3);
            asm.EmitU32(addrLastSrcFmt);            // mov [addrLastSrcFmt], eax
            asm.Emit(0x89, 0x15);
            asm.EmitU32(addrLastConcFmt);           // mov [addrLastConcFmt], edx
            asm.Emit(0x8B, 0x4D, 0xE4);             // mov ecx, [ebp-28] (SampleCount)
            asm.Emit(0x89, 0x0D);
            asm.EmitU32(addrLastSamples);           // mov [addrLastSamples], ecx
            asm.Emit(0x8B, 0x4D, 0xD0);             // mov ecx, [ebp-48] (Width)
            asm.Emit(0x89, 0x0D);
            asm.EmitU32(addrLastWidth);             // mov [addrLastWidth], ecx
            asm.Emit(0x8B, 0x4D, 0xD4);             // mov ecx, [ebp-44] (Height)
            asm.Emit(0x89, 0x0D);
            asm.EmitU32(addrLastHeight);            // mov [addrLastHeight], ecx
            asm.Emit(0x8B, 0x4D, 0xDC);             // mov ecx, [ebp-36] (ArraySize)
            asm.Emit(0x89, 0x0D);
            asm.EmitU32(addrLastArray);             // mov [addrLastArray], ecx
            asm.Emit(0x8B, 0x4D, 0xD8);             // mov ecx, [ebp-40] (MipLevels)
            asm.Emit(0x89, 0x0D);
            asm.EmitU32(addrLastMips);              // mov [addrLastMips], ecx

            asm.Emit(0xFF, 0x75, 0x14);             // push dword ptr [ebp+20] (ppSRView)
            asm.Emit(0x8D, 0x45, 0xB8);             // lea eax, [ebp-72] (&srvDesc)
            asm.Emit(0x50);                         // push eax
            asm.Emit(0xFF, 0x75, 0x0C);             // push dword ptr [ebp+12] (pResource)
            asm.Emit(0xFF, 0x75, 0x08);             // push dword ptr [ebp+8]  (device)
            asm.Emit(0xFF, 0x15);                   // call dword ptr [addrOrigPtr]
            asm.EmitU32(addrOrigPtr);

            asm.Emit(0xA3);
            asm.EmitU32(addrLastHr);                // mov [addrLastHr], eax
            asm.Emit(0xF0, 0xFF, 0x05);             // lock inc dword ptr [addrCount]
            asm.EmitU32(addrCount);

            asm.Emit(0x89, 0xEC);                   // mov esp, ebp
            asm.Emit(0x5D);                         // pop ebp
            asm.Emit(0xC2, 0x10, 0x00);             // ret 16

            // Fallback: forward original arguments unchanged (pDesc == NULL)
            asm.Label("call_orig_null");
            asm.Emit(0xFF, 0x75, 0x14);             // push dword ptr [ebp+20] (ppSRView)
            asm.Emit(0xFF, 0x75, 0x10);             // push dword ptr [ebp+16] (pDesc)
            asm.Emit(0xFF, 0x75, 0x0C);             // push dword ptr [ebp+12] (pResource)
            asm.Emit(0xFF, 0x75, 0x08);             // push dword ptr [ebp+8]  (device)
            asm.Emit(0xFF, 0x15);                   // call dword ptr [addrOrigPtr]
            asm.EmitU32(addrOrigPtr);
            asm.Emit(0x89, 0xEC);                   // mov esp, ebp
            asm.Emit(0x5D);                         // pop ebp
            asm.Emit(0xC2, 0x10, 0x00);             // ret 16

            return asm.Finish();
        }

        private static void ReleaseCom(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero)
            {
                return;
            }

            IntPtr* vtbl = *(IntPtr**)ptr;
            var release = (ReleaseDelegate)Marshal.GetDelegateForFunctionPointer(vtbl[2], typeof(ReleaseDelegate));
            release(ptr);
        }

        private sealed class X86Emitter
        {
            private readonly List<byte> _buf = new List<byte>(256);
            private readonly Dictionary<string, int> _labels = new Dictionary<string, int>();
            private readonly List<KeyValuePair<int, string>> _fixups = new List<KeyValuePair<int, string>>();

            public void Emit(params byte[] bytes)
            {
                for (int i = 0; i < bytes.Length; i++)
                {
                    _buf.Add(bytes[i]);
                }
            }

            public void EmitU32(uint value)
            {
                _buf.Add((byte)(value & 0xFF));
                _buf.Add((byte)((value >> 8) & 0xFF));
                _buf.Add((byte)((value >> 16) & 0xFF));
                _buf.Add((byte)((value >> 24) & 0xFF));
            }

            public void Label(string name)
            {
                _labels[name] = _buf.Count;
            }

            public void Jmp32(string label)
            {
                _buf.Add(0xE9);
                _fixups.Add(new KeyValuePair<int, string>(_buf.Count, label));
                EmitU32(0);
            }

            public void Jne32(string label)
            {
                _buf.Add(0x0F);
                _buf.Add(0x85);
                _fixups.Add(new KeyValuePair<int, string>(_buf.Count, label));
                EmitU32(0);
            }

            public void Ja32(string label)
            {
                _buf.Add(0x0F);
                _buf.Add(0x87);
                _fixups.Add(new KeyValuePair<int, string>(_buf.Count, label));
                EmitU32(0);
            }

            public byte[] Finish()
            {
                byte[] result = _buf.ToArray();
                for (int i = 0; i < _fixups.Count; i++)
                {
                    int patchPos = _fixups[i].Key;
                    string targetName = _fixups[i].Value;
                    int targetPos = _labels[targetName];
                    int rel = targetPos - (patchPos + 4);
                    result[patchPos + 0] = (byte)(rel & 0xFF);
                    result[patchPos + 1] = (byte)((rel >> 8) & 0xFF);
                    result[patchPos + 2] = (byte)((rel >> 16) & 0xFF);
                    result[patchPos + 3] = (byte)((rel >> 24) & 0xFF);
                }
                return result;
            }
        }
    }
}
