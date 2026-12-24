using System;
using System.Text;

namespace PlayLink
{
    /// <summary>公共大厅房间信息（通过 MQTT 大厅主题广播，8 秒无心跳自动过期）。</summary>
    public class LobbyRoom
    {
        public string Code = "";
        public string Name = "";
        public string Ports = "";
        public string HostId = "";
        public bool HasPassword;
        public bool Vnic;
        public int LastSeen;
        public bool FromLan;
    }

    public static class LobbyProtocol
    {
        public const string Topic = "playlink/v2/lobby";

        public static string BuildBeacon(string code, string name, string ports, bool hasPassword, bool vnic, string hostId)
        {
            return "t=lobby&code=" + (code ?? "") +
                   "&name=" + Uri.EscapeDataString(name ?? "") +
                   "&p=" + Uri.EscapeDataString(ports ?? "") +
                   "&pw=" + (hasPassword ? "1" : "0") +
                   "&vn=" + (vnic ? "1" : "0") +
                   "&id=" + Uri.EscapeDataString(hostId ?? "");
        }

        public static string BuildBye(string code, string hostId)
        {
            return "t=lobbybye&code=" + (code ?? "") + "&id=" + Uri.EscapeDataString(hostId ?? "");
        }

        public static bool TryParse(string s, LobbyRoom room, out bool bye)
        {
            bye = false;
            if (string.IsNullOrEmpty(s) || room == null) return false;
            string t = Util.ParseKV(s, "t");
            if (t != "lobby" && t != "lobbybye") return false;
            string code = (Util.ParseKV(s, "code") ?? "").Trim().ToUpperInvariant();
            if (code.Length != 6) return false;
            room.Code = code;
            room.HostId = Util.ParseKV(s, "id") ?? "";
            if (t == "lobbybye") { bye = true; return true; }
            room.Name = Uri.UnescapeDataString(Util.ParseKV(s, "name") ?? "");
            room.Ports = Uri.UnescapeDataString(Util.ParseKV(s, "p") ?? "");
            room.HasPassword = Util.ParseKV(s, "pw") == "1";
            room.Vnic = Util.ParseKV(s, "vn") == "1";
            return true;
        }
    }
}