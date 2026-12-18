using System;
using System.Runtime.InteropServices;

namespace PlayLink
{
    // =====================================================================
    // Epic Online Services (EOSSDK-Win64-Shipping.dll) 原生 ABI 绑定
    // 结构体布局与官方 EOS C# SDK (Epic.OnlineServices) 生成的内部结构一一对应，
    // 版本常量取自 EOS SDK 1.17+（OPTIONS_API_LATEST = 15 等）。
    // 采用动态加载（LoadLibrary + GetProcAddress），不依赖导入表。
    // =====================================================================

    [StructLayout(LayoutKind.Sequential)]
    internal struct EosInitializeOptions
    {
        public int ApiVersion;                  // 5
        public IntPtr AllocateMemoryFunction;
        public IntPtr ReallocateMemoryFunction;
        public IntPtr ReleaseMemoryFunction;
        public IntPtr ProductName;
        public IntPtr ProductVersion;
        public IntPtr Reserved;
        public IntPtr SystemInitializeOptions;
        public IntPtr OverrideThreadAffinity;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EosClientCredentials
    {
        public IntPtr ClientId;
        public IntPtr ClientSecret;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EosPlatformOptions
    {
        public int ApiVersion;                  // 15
        public IntPtr Reserved;
        public IntPtr ProductId;
        public IntPtr SandboxId;
        public EosClientCredentials ClientCredentials;
        public int IsServer;
        public IntPtr EncryptionKey;
        public IntPtr OverrideCountryCode;
        public IntPtr OverrideLocaleCode;
        public IntPtr DeploymentId;
        public int Flags;
        public IntPtr CacheDirectory;
        public uint TickBudgetInMilliseconds;
        public IntPtr RTCOptions;
        public IntPtr IntegratedPlatformOptionsContainerHandle;
        public IntPtr SystemSpecificOptions;
        public IntPtr TaskNetworkTimeoutSeconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EosConnectCreateDeviceIdOptions
    {
        public int ApiVersion;                  // 1
        public IntPtr DeviceModel;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EosConnectCredentials
    {
        public int ApiVersion;                  // 1
        public IntPtr Token;
        public int Type;                        // 10 = EOS_ECT_DEVICEID_ACCESS_TOKEN
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EosConnectUserLoginInfo
    {
        public int ApiVersion;                  // 2
        public IntPtr DisplayName;
        public IntPtr NsaIdToken;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EosConnectLoginOptions
    {
        public int ApiVersion;                  // 2
        public IntPtr Credentials;              // -> EosConnectCredentials
        public IntPtr UserLoginInfo;            // -> EosConnectUserLoginInfo
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EosP2PSendPacketOptions
    {
        public int ApiVersion;                  // 3
        public IntPtr LocalUserId;
        public IntPtr RemoteUserId;
        public IntPtr SocketId;                 // -> SocketId 结构
        public byte Channel;
        public uint DataLengthBytes;
        public IntPtr Data;
        public int AllowDelayedDelivery;
        public int Reliability;                 // 0 = UnreliableUnordered
        public int DisableAutoAcceptConnection;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct EosP2PGetNextPacketSizeOptions
    {
        public int ApiVersion;                  // 2
        public IntPtr LocalUserId;
        public IntPtr RequestedChannel;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct EosP2PReceivePacketOptions
    {
        public int ApiVersion;                  // 2
        public IntPtr LocalUserId;
        public uint MaxDataSizeBytes;
        public IntPtr RequestedChannel;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EosP2PAcceptConnectionOptions
    {
        public int ApiVersion;                  // 1
        public IntPtr LocalUserId;
        public IntPtr RemoteUserId;
        public IntPtr SocketId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EosP2PAddNotifyConnectionRequestOptions
    {
        public int ApiVersion;                  // 1
        public IntPtr LocalUserId;
        public IntPtr SocketId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EosP2PCloseConnectionOptions
    {
        public int ApiVersion;                  // 1
        public IntPtr LocalUserId;
        public IntPtr RemoteUserId;
        public IntPtr SocketId;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void EosOnCreateDeviceIdCb(IntPtr data);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void EosOnConnectLoginCb(IntPtr data);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void EosOnIncomingConnectionRequestCb(IntPtr data);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int EosInitializeFn(ref EosInitializeOptions o);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int EosShutdownFn();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate IntPtr EosPlatformCreateFn(ref EosPlatformOptions o);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void EosPlatformTickFn(IntPtr h);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void EosPlatformReleaseFn(IntPtr h);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate IntPtr EosPlatformGetInterfaceFn(IntPtr h);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void EosConnectCreateDeviceIdFn(IntPtr h, ref EosConnectCreateDeviceIdOptions o, IntPtr clientData, EosOnCreateDeviceIdCb cb);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void EosConnectLoginFn(IntPtr h, ref EosConnectLoginOptions o, IntPtr clientData, EosOnConnectLoginCb cb);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate IntPtr EosConnectGetLoggedInUserByIndexFn(IntPtr h, int index);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int EosP2PSendPacketFn(IntPtr h, ref EosP2PSendPacketOptions o);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int EosP2PGetNextPacketSizeFn(IntPtr h, ref EosP2PGetNextPacketSizeOptions o, out uint size);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int EosP2PReceivePacketFn(IntPtr h, ref EosP2PReceivePacketOptions o, out IntPtr peerId, IntPtr socketId, out byte channel, IntPtr data, out uint written);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int EosP2PAcceptConnectionFn(IntPtr h, ref EosP2PAcceptConnectionOptions o);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate ulong EosP2PAddNotifyConnectionRequestFn(IntPtr h, ref EosP2PAddNotifyConnectionRequestOptions o, IntPtr clientData, EosOnIncomingConnectionRequestCb cb);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int EosP2PCloseConnectionFn(IntPtr h, ref EosP2PCloseConnectionOptions o);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void EosP2PRemoveNotifyFn(IntPtr h, ulong notificationId);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate IntPtr EosEResultToStringFn(int r);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate IntPtr EosProductUserIdFromStringFn(IntPtr s);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int EosProductUserIdToStringFn(IntPtr id, IntPtr buf, ref int len);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int EosProductUserIdIsValidFn(IntPtr id);

    internal static class EosApi
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr LoadLibraryExW(string path, IntPtr hFile, uint flags);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false)]
        static extern IntPtr GetProcAddress(IntPtr mod, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool FreeLibrary(IntPtr mod);

        public static IntPtr Module;
        public static string LoadedPath = "";

        public static EosInitializeFn Initialize;
        public static EosShutdownFn Shutdown;
        public static EosPlatformCreateFn PlatformCreate;
        public static EosPlatformTickFn PlatformTick;
        public static EosPlatformReleaseFn PlatformRelease;
        public static EosPlatformGetInterfaceFn GetConnectInterface;
        public static EosPlatformGetInterfaceFn GetP2PInterface;
        public static EosConnectCreateDeviceIdFn ConnectCreateDeviceId;
        public static EosConnectLoginFn ConnectLogin;
        public static EosConnectGetLoggedInUserByIndexFn ConnectGetLoggedInUserByIndex;
        public static EosP2PSendPacketFn P2PSendPacket;
        public static EosP2PGetNextPacketSizeFn P2PGetNextPacketSize;
        public static EosP2PReceivePacketFn P2PReceivePacket;
        public static EosP2PAcceptConnectionFn P2PAcceptConnection;
        public static EosP2PAddNotifyConnectionRequestFn P2PAddNotifyConnectionRequest;
        public static EosP2PCloseConnectionFn P2PCloseConnection;
        public static EosP2PRemoveNotifyFn P2PRemoveNotify;
        public static EosEResultToStringFn ResultToString;
        public static EosProductUserIdFromStringFn ProductUserIdFromString;
        public static EosProductUserIdToStringFn ProductUserIdToString;
        public static EosProductUserIdIsValidFn ProductUserIdIsValid;

        public static bool Loaded { get { return Module != IntPtr.Zero; } }

        public static bool Load(string path, out string error)
        {
            error = null;
            if (Loaded) return true;
            if (IntPtr.Size != 8) { error = "Epic 网络需要 64 位系统（当前是 32 位进程）"; return false; }
            if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) { error = "找不到 EOS 运行库 EOSSDK-Win64-Shipping.dll（路径: " + path + "）"; return false; }
            IntPtr mod = LoadLibraryExW(path, IntPtr.Zero, 0x00000008 /* LOAD_WITH_ALTERED_SEARCH_PATH */);
            if (mod == IntPtr.Zero) { error = "加载 EOS 运行库失败（错误码 " + Marshal.GetLastWin32Error() + "）"; return false; }
            try
            {
                Initialize = Get<EosInitializeFn>(mod, "EOS_Initialize");
                Shutdown = Get<EosShutdownFn>(mod, "EOS_Shutdown");
                PlatformCreate = Get<EosPlatformCreateFn>(mod, "EOS_Platform_Create");
                PlatformTick = Get<EosPlatformTickFn>(mod, "EOS_Platform_Tick");
                PlatformRelease = Get<EosPlatformReleaseFn>(mod, "EOS_Platform_Release");
                GetConnectInterface = Get<EosPlatformGetInterfaceFn>(mod, "EOS_Platform_GetConnectInterface");
                GetP2PInterface = Get<EosPlatformGetInterfaceFn>(mod, "EOS_Platform_GetP2PInterface");
                ConnectCreateDeviceId = Get<EosConnectCreateDeviceIdFn>(mod, "EOS_Connect_CreateDeviceId");
                ConnectLogin = Get<EosConnectLoginFn>(mod, "EOS_Connect_Login");
                ConnectGetLoggedInUserByIndex = Get<EosConnectGetLoggedInUserByIndexFn>(mod, "EOS_Connect_GetLoggedInUserByIndex");
                P2PSendPacket = Get<EosP2PSendPacketFn>(mod, "EOS_P2P_SendPacket");
                P2PGetNextPacketSize = Get<EosP2PGetNextPacketSizeFn>(mod, "EOS_P2P_GetNextReceivedPacketSize");
                P2PReceivePacket = Get<EosP2PReceivePacketFn>(mod, "EOS_P2P_ReceivePacket");
                P2PAcceptConnection = Get<EosP2PAcceptConnectionFn>(mod, "EOS_P2P_AcceptConnection");
                P2PAddNotifyConnectionRequest = Get<EosP2PAddNotifyConnectionRequestFn>(mod, "EOS_P2P_AddNotifyPeerConnectionRequest");
                P2PCloseConnection = Get<EosP2PCloseConnectionFn>(mod, "EOS_P2P_CloseConnection");
                P2PRemoveNotify = Get<EosP2PRemoveNotifyFn>(mod, "EOS_P2P_RemoveNotifyPeerConnectionRequest");
                ResultToString = Get<EosEResultToStringFn>(mod, "EOS_EResult_ToString");
                ProductUserIdFromString = Get<EosProductUserIdFromStringFn>(mod, "EOS_ProductUserId_FromString");
                ProductUserIdToString = Get<EosProductUserIdToStringFn>(mod, "EOS_ProductUserId_ToString");
                ProductUserIdIsValid = Get<EosProductUserIdIsValidFn>(mod, "EOS_ProductUserId_IsValid");
            }
            catch (Exception ex)
            {
                error = "EOS 运行库导出函数解析失败: " + ex.Message;
                try { FreeLibrary(mod); } catch { }
                return false;
            }
            System.Collections.Generic.List<string> missing = new System.Collections.Generic.List<string>();
            if (Initialize == null) missing.Add("EOS_Initialize");
            if (Shutdown == null) missing.Add("EOS_Shutdown");
            if (PlatformCreate == null) missing.Add("EOS_Platform_Create");
            if (PlatformTick == null) missing.Add("EOS_Platform_Tick");
            if (PlatformRelease == null) missing.Add("EOS_Platform_Release");
            if (GetConnectInterface == null) missing.Add("EOS_Platform_GetConnectInterface");
            if (GetP2PInterface == null) missing.Add("EOS_Platform_GetP2PInterface");
            if (ConnectCreateDeviceId == null) missing.Add("EOS_Connect_CreateDeviceId");
            if (ConnectLogin == null) missing.Add("EOS_Connect_Login");
            if (P2PSendPacket == null) missing.Add("EOS_P2P_SendPacket");
            if (P2PGetNextPacketSize == null) missing.Add("EOS_P2P_GetNextReceivedPacketSize");
            if (P2PReceivePacket == null) missing.Add("EOS_P2P_ReceivePacket");
            if (P2PAcceptConnection == null) missing.Add("EOS_P2P_AcceptConnection");
            if (P2PAddNotifyConnectionRequest == null) missing.Add("EOS_P2P_AddNotifyPeerConnectionRequest");
            if (ProductUserIdFromString == null) missing.Add("EOS_ProductUserId_FromString");
            if (ProductUserIdToString == null) missing.Add("EOS_ProductUserId_ToString");
            if (missing.Count > 0)
            {
                error = "EOS 运行库版本不匹配（缺少导出函数: " + string.Join(",", missing.ToArray()) + "）";
                try { FreeLibrary(mod); } catch { }
                return false;
            }
            Module = mod;
            LoadedPath = path;
            return true;
        }

        static T Get<T>(IntPtr mod, string name) where T : class
        {
            IntPtr p = GetProcAddress(mod, name);
            if (p == IntPtr.Zero) return null;
            return (T)(object)Marshal.GetDelegateForFunctionPointer(p, typeof(T));
        }

        public static string ResultName(int r)
        {
            try
            {
                if (ResultToString != null)
                {
                    IntPtr p = ResultToString(r);
                    if (p != IntPtr.Zero) return Marshal.PtrToStringAnsi(p);
                }
            }
            catch { }
            return "EOS_Result_" + r;
        }

        /// <summary>把 EOS 的结果码翻译成好懂的中文提示。</summary>
        public static string ResultHint(int r)
        {
            switch (r)
            {
                case 0: return "成功";
                case 1: return "网络不可用";
                case 2: return "凭据无效（请检查 Client ID / Client Secret）";
                case 3: return "用户无效";
                case 4: return "认证失败（请检查 Product ID / Sandbox ID / Deployment ID 是否正确、Client 是否有权限）";
                case 5: return "访问被拒绝（请检查 Epic 开发者后台的 Client 策略 / 权限）";
                case 6: return "缺少权限（请在 Epic 开发者后台为该 Client 勾选 Connect / P2P 权限）";
                case 9: return "操作正在进行中";
                case 10: return "参数无效";
                case 24: return "设备 ID 已存在";
                case 26: return "Sandbox ID 无效";
                case 27: return "请求超时";
                case 32: return "Deployment ID 无效";
                case 33: return "Product ID 无效";
                case 35: return "Epic 服务暂时不可用";
                default: return "";
            }
        }
    }
}