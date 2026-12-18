using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace PlayLink
{
    /// <summary>
    /// 读取本机的 TCP 监听端口 / UDP 端点及其所属进程（iphlpapi 的 GetExtendedTcpTable / GetExtendedUdpTable），
    /// 用来识别正在运行的游戏实际监听在哪些端口上，从而自动校正「游戏端口预设」（普通权限即可，不需要管理员）。
    /// </summary>
    public static class NetPorts
    {
        [DllImport("iphlpapi.dll", SetLastError = true)]
        static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

        [DllImport("iphlpapi.dll", SetLastError = true)]
        static extern uint GetExtendedUdpTable(IntPtr pUdpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

        const int AF_INET = 2;
        const int TCP_TABLE_OWNER_PID_LISTENER = 3;
        const int UDP_TABLE_OWNER_PID = 1;
        const uint ERROR_INSUFFICIENT_BUFFER = 122;
        const uint LOOPBACK = 0x0100007F;      // 127.0.0.1（网络序）
        const int EPHEMERAL_MIN = 49152;       // Windows 默认动态端口起点

        struct RawRow
        {
            public bool Udp;
            public int Port;
            public bool Loopback;
            public int Pid;
        }

        static List<RawRow> ReadTable(bool tcp)
        {
            List<RawRow> rows = new List<RawRow>();
            int size = 64 * 1024;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                IntPtr buf = IntPtr.Zero;
                try
                {
                    buf = Marshal.AllocHGlobal(size);
                    int sz = size;
                    uint r = tcp
                        ? GetExtendedTcpTable(buf, ref sz, false, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0)
                        : GetExtendedUdpTable(buf, ref sz, false, AF_INET, UDP_TABLE_OWNER_PID, 0);
                    if (r == 0) { ParseRows(buf, tcp, rows); return rows; }
                    if (r != ERROR_INSUFFICIENT_BUFFER) return rows;
                    size = (sz > size ? sz : size) + 16 * 1024;
                }
                catch { return rows; }
                finally { if (buf != IntPtr.Zero) try { Marshal.FreeHGlobal(buf); } catch { } }
            }
            return rows;
        }

        static void ParseRows(IntPtr buf, bool tcp, List<RawRow> rows)
        {
            int count = Marshal.ReadInt32(buf, 0);
            int rowSize = tcp ? 24 : 12;
            long baseAddr = buf.ToInt64() + 4;
            for (int i = 0; i < count; i++)
            {
                IntPtr r = (IntPtr)(baseAddr + (long)i * rowSize);
                uint laddr = (uint)Marshal.ReadInt32(r, tcp ? 4 : 0);
                int lport = Marshal.ReadInt32(r, tcp ? 8 : 4) & 0xFFFF;
                int pid = Marshal.ReadInt32(r, tcp ? 20 : 8);
                RawRow row = new RawRow();
                row.Udp = !tcp;
                row.Port = ((lport & 0xFF) << 8) | ((lport >> 8) & 0xFF); // 端口是网络字节序，低 16 位
                row.Loopback = (laddr == LOOPBACK);
                row.Pid = pid;
                rows.Add(row);
            }
        }

        /// <summary>
        /// 取指定进程「对外可访问」的监听端口：过滤掉只绑定 127.0.0.1 的端口与系统动态端口段
        /// （动态端口仅在没有任何可用端口时兜底返回），按端口号升序，最多 16 个。
        /// </summary>
        public static List<PortMap> ForProcess(int pid)
        {
            List<PortMap> normal = new List<PortMap>();
            List<PortMap> fallback = new List<PortMap>();
            if (pid <= 0) return normal;
            HashSet<string> seen = new HashSet<string>();
            try
            {
                List<RawRow> rows = ReadTable(true);
                rows.AddRange(ReadTable(false));
                List<int> ports = new List<int>();
                Dictionary<int, int> isUdp = new Dictionary<int, int>();
                foreach (RawRow row in rows)
                {
                    if (row.Pid != pid) continue;
                    if (row.Port < 1 || row.Port > 65535) continue;
                    if (row.Loopback && row.Port < 1024) continue;
                    string key = (row.Udp ? "u" : "t") + row.Port;
                    if (!seen.Add(key)) continue;
                    PortMap pm = new PortMap(row.Udp, row.Port);
                    if (row.Loopback || row.Port >= EPHEMERAL_MIN) { if (fallback.Count < 16) fallback.Add(pm); }
                    else if (normal.Count < 16) normal.Add(pm);
                }
            }
            catch { }
            List<PortMap> res = normal.Count > 0 ? normal : fallback;
            res.Sort(delegate (PortMap a, PortMap b)
            {
                if (a.Port != b.Port) return a.Port.CompareTo(b.Port);
                return a.Udp == b.Udp ? 0 : (a.Udp ? 1 : -1); // 同端口 TCP 排在 UDP 前面
            });
            return res;
        }
    }
}