using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace PlayLink
{
    public class Preset
    {
        public string Name;
        public string Ports;
        public string Tip;
        public bool NeedVnic; // 该游戏靠局域网广播自动搜房，推荐（选中时自动勾选）启用虚拟网卡
        public string[] Exes; // 检测运行中游戏用的进程名（不含 .exe，不区分大小写）
        public string TitleKey; // 不为空时还要求窗口标题包含该关键字（用于 javaw、hl2 等不可靠进程名）
        public Preset(string n, string p, string t, bool needVnic = false, string exes = null, string titleKey = null)
        {
            Name = n; Ports = p; Tip = t; NeedVnic = needVnic;
            Exes = string.IsNullOrEmpty(exes) ? new string[0] : exes.Split(',');
            TitleKey = titleKey ?? "";
        }
    }

    public static class Presets
    {
        static readonly List<Preset> Builtin = new List<Preset>(new Preset[] {
            new Preset("自定义（手动填端口）", "", "按游戏实际监听的端口填写，如 tcp:25565,udp:24642"),
            new Preset("Minecraft Java 版", "tcp:25565", "朋友：多人游戏 → 直接连接 → 输入 127.0.0.1:25565", false, "javaw,java", "minecraft"),
            new Preset("Minecraft 基岩版", "udp:19132", "朋友：服务器列表 → 添加服务器 → 127.0.0.1:19132", false, "Minecraft.Windows"),
            new Preset("泰拉瑞亚 Terraria", "tcp:7777", "朋友：多人模式 → 通过 IP 加入 → 127.0.0.1:7777", false, "Terraria"),
            new Preset("星露谷物语 Stardew Valley", "udp:24642", "朋友：合作 → 加入局域网游戏（或输入 IP 127.0.0.1）", false, "Stardew Valley"),
            new Preset("沙丘蟹行者 DuneCrawl", "udp:7777", "需勾选虚拟网卡：游戏内 Esc → 在线 → 网络系统选「LAN Only」→ 开始在线游戏；朋友点「加入在线游戏」自动搜房", true, "DuneCrawl"),
            new Preset("饥荒联机版 Don't Starve Together", "udp:10888,udp:10998,udp:10999,udp:27016", "朋友：浏览游戏 → 输入 127.0.0.1 加入", false, "dontstarve_steam,dontstarve_steam_x64"),
            new Preset("英灵神殿 Valheim", "udp:2456-2458", "朋友：加入游戏 → 添加服务器 → 127.0.0.1:2457", false, "valheim"),
            new Preset("幻兽帕鲁 Palworld", "udp:8211", "朋友：加入多人游戏 → 输入 127.0.0.1:8211", false, "Palworld-Win64-Shipping,Palworld"),
            new Preset("木筏求生 Raft", "udp:27015-27016", "朋友：多人游戏 → 加入 → 输入 127.0.0.1:27015 加入（房主在多人游戏里开房）", false, "Raft"),
            new Preset("雾锁王国 Enshrouded", "udp:15636,udp:15637", "朋友：加入 → 输入 127.0.0.1:15637", false, "enshrouded"),
            new Preset("方舟：生存进化 ARK: Survival Evolved", "udp:7777,udp:7778,udp:27015", "朋友：加入游戏 → 服务器列表筛选或直连 127.0.0.1:7777", false, "ShooterGame"),
            new Preset("方舟：生存飞升 ARK: Survival Ascended", "udp:7777,udp:27015", "朋友：加入游戏 → 非专用会话搜索或直连 127.0.0.1:7777", false, "ArkAscended"),
            new Preset("森林 The Forest", "udp:8766,udp:9700,udp:27015", "朋友：加入游戏 → 输入 127.0.0.1", false, "TheForest"),
            new Preset("森林之子 Sons of the Forest", "udp:8766,udp:27016,udp:9700", "朋友：多人游戏 → 加入 → 输入 127.0.0.1:8766", false, "SonsOfTheForest"),
            new Preset("七日杀 7 Days to Die", "tcp:26900,udp:26900-26903", "朋友：加入游戏 → 连接 127.0.0.1:26900（或服务器列表搜 127.0.0.1）", false, "7DaysToDie"),
            new Preset("深岩银河 Deep Rock Galactic", "udp:34197", "朋友：服务器列表搜索 127.0.0.1 或直接加入", false, "FSD-Win64-Shipping"),
            new Preset("致命公司 Lethal Company", "udp:24642", "朋友：输入 127.0.0.1 加入", false, "Lethal Company"),
            new Preset("僵尸毁灭工程 Project Zomboid", "udp:16261-16262", "朋友：加入服务器 → 127.0.0.1:16261", false, "ProjectZomboid64,ProjectZomboid32"),
            new Preset("夜族崛起 V Rising", "udp:9876,udp:9877", "朋友：联机游戏 → 直接连接 → 输入 127.0.0.1:9876", false, "VRising"),
            new Preset("地心护核者 Core Keeper", "udp:27015,udp:27016", "朋友：加入游戏 → 输入 127.0.0.1:27015（或局域网列表）", false, "CoreKeeper"),
            new Preset("异星工厂 Factorio", "udp:34197", "朋友：多人游戏 → 加入地址 → 127.0.0.1:34197", false, "factorio"),
            new Preset("幸福工厂 Satisfactory", "tcp:7777,udp:7777", "朋友：加入游戏 → 输入 127.0.0.1:7777", false, "FactoryGame-Win64-Shipping,Satisfactory-Win64-Shipping"),
            new Preset("雨中冒险2 Risk of Rain 2", "udp:7777,udp:27015", "房主控制台输入 host 1；朋友 Ctrl+Alt+` 输入 connect 127.0.0.1:7777", false, "Risk of Rain 2"),
            new Preset("无主之地2 Borderlands 2", "tcp:7777,udp:7777,udp:14001", "朋友：局域网游戏 → 搜索 127.0.0.1 加入", false, "Borderlands2"),
            new Preset("求生之路2 / 起源引擎游戏", "udp:27015,tcp:27015", "朋友：控制台 connect 127.0.0.1:27015", false, "left4dead2"),
            new Preset("Garry's Mod", "udp:27015", "朋友：控制台 connect 127.0.0.1:27015", false, "hl2", "garry"),
            new Preset("魔兽争霸3 Warcraft III（重制版/经典版）", "tcp:6112-6119,udp:6112-6119", "朋友：局域网游戏 → 刷新列表即可看到房主", false, "Warcraft III,war3"),
            new Preset("帝国时代2 决定版 Age of Empires II DE", "tcp:8888,udp:9999", "朋友：多人游戏 → 局域网 → 刷新/加入 127.0.0.1", false, "AoE2DE_s"),
            new Preset("未转变者 Unturned", "udp:27015-27016", "朋友：连接 → 地址填 127.0.0.1:27015", false, "Unturned"),
            new Preset("腐蚀 Rust", "udp:28015", "朋友：F1 控制台输入 connect 127.0.0.1:28015", false, "RustClient"),
            new Preset("潜渊症 Barotrauma", "udp:27015,udp:27016", "朋友：加入 → 直连 127.0.0.1:27015", false, "Barotrauma"),
            new Preset("星界边境 Starbound", "tcp:21025", "朋友：多人游戏 → 通过 IP 加入 → 输入 127.0.0.1（端口填 21025）", false, "starbound"),
            new Preset("武装突袭3 Arma 3", "udp:2302-2306", "朋友：多人游戏 → 直接连接 → 地址填 127.0.0.1 端口 2302", false, "arma3_x64,arma3"),
            new Preset("DayZ", "udp:2302-2305,udp:27016", "朋友：启动器 → 直接连接 → 输入 127.0.0.1:2302", false, "DayZ_x64,DayZ"),
            new Preset("流放者柯南 Conan Exiles", "tcp:7777,udp:7777,udp:7778,udp:27015", "朋友：服务器列表搜 127.0.0.1 或直连 127.0.0.1:7777", false, "ConanSandbox,ConanSandbox-Win64-Shipping"),
            new Preset("杀戮空间2 Killing Floor 2", "udp:7777,udp:20560,udp:27015", "朋友：控制台输入 open 127.0.0.1:7777", false, "KFGame"),
            new Preset("FiveM（GTA5 联机平台）", "tcp:30120,udp:30120", "朋友：F8 控制台输入 connect 127.0.0.1:30120", false, "FiveM_GTAProcess,FiveM"),
            new Preset("OpenTTD（运输大亨）", "tcp:3979,udp:3979", "朋友：多人游戏 → 连接 → 地址填 127.0.0.1:3979", false, "openttd"),
            new Preset("反恐精英1.6 / 半条命（GoldSrc 引擎）", "udp:27015", "朋友：控制台 connect 127.0.0.1:27015（或局域网列表刷新）", false, "hl"),
            new Preset("Among Us（太空狼人杀）", "udp:22023", "需勾选虚拟网卡：游戏内选「局域网」创建房间，朋友刷新列表自动发现（默认端口 22023）", true, "Among Us"),
            new Preset("太空工程师 Space Engineers", "udp:27016", "朋友：加入游戏 → 直连/局域网搜索 127.0.0.1:27016（房主开本地世界后允许联机）", false, "SpaceEngineers"),
            new Preset("SCP：秘密实验室 SCP: Secret Laboratory", "udp:7777", "朋友：直连服务器 127.0.0.1:7777（房主用 Dedicated Server 或本地开服）", false, "SCPSL"),
            new Preset("Teeworlds（DDNet 等）", "udp:8303", "朋友：连接到 127.0.0.1:8303", false, "teeworlds,DDNet"),
            new Preset("Xonotic", "udp:26000", "朋友：多人游戏 → 服务器地址填 127.0.0.1:26000", false, "xonotic-x64,xonotic"),
            new Preset("OpenRA（命令与征服/红警开源版）", "tcp:1234,udp:1234", "朋友：多人游戏 → 直接连接 → 127.0.0.1:1234", false, "OpenRA"),
            new Preset("tModLoader（泰拉瑞亚模组版）", "tcp:7777", "朋友：多人模式 → 通过 IP 加入 → 127.0.0.1:7777", false, "tModLoader,tModLoader64"),
            new Preset("Sven Co-op（半条命联机模组）", "udp:27015", "朋友：控制台 connect 127.0.0.1:27015", false, "svencoop"),

            new Preset("Vintage Story", "tcp:42420", "朋友：多人游戏 → 通过 IP 加入 → 127.0.0.1:42420", false, "Vintagestory"),
            new Preset("Necesse", "tcp:14159", "朋友：多人游戏 → 加入 → 输入 127.0.0.1:14159", false, "Necesse"),
            new Preset("Portal Knights", "udp:7777", "朋友：加入游戏 → 输入 127.0.0.1:7777", false, "PortalKnights"),
            new Preset("StarCraft: Brood War / Remastered", "udp:6112", "朋友：多人游戏 → 局域网 → 输入 127.0.0.1", false, "StarCraft,StarCraft Remastered"),
            new Preset("Warcraft II: Battle.net Edition", "udp:6112", "朋友：多人游戏 → 局域网 → 输入 127.0.0.1", false, "Warcraft II BNE,Warcraft II"),
            new Preset("Star Wars Jedi Knight: Jedi Academy", "udp:29070", "朋友：控制台 connect 127.0.0.1:29070", false, "jamp,jediacademy"),
            new Preset("Quake III Arena", "udp:27960", "朋友：控制台 connect 127.0.0.1:27960", false, "quake3,ioquake3"),
            new Preset("Quake Live", "udp:27960", "朋友：控制台 connect 127.0.0.1:27960", false, "quakelive,quakelive_steam"),
            new Preset("Wolfenstein: Enemy Territory", "udp:27960", "朋友：控制台 connect 127.0.0.1:27960", false, "et,etl"),
            new Preset("Unreal Tournament 2004", "udp:7777", "朋友：控制台 open 127.0.0.1:7777", false, "ut2004"),
            new Preset("Unreal Tournament 3", "udp:7777", "朋友：控制台 open 127.0.0.1:7777", false, "UT3"),
            new Preset("Unreal Tournament (UT99)", "udp:7777", "朋友：控制台 open 127.0.0.1:7777", false, "UT,UnrealTournament"),
            new Preset("Zandronum (Doom 联机)", "udp:10666", "朋友：控制台 connect 127.0.0.1:10666", false, "zandronum,zandronum-server"),
            new Preset("AssaultCube", "udp:28763", "朋友：控制台 connect 127.0.0.1:28763", false, "assaultcube,ac_client"),
            new Preset("Warsow", "udp:44400", "朋友：控制台 connect 127.0.0.1:44400", false, "warsow,warsow_x64"),
            new Preset("Sauerbraten (Cube 2)", "udp:28785", "朋友：控制台 connect 127.0.0.1:28785", false, "sauerbraten,sauer_client"),
            new Preset("0 A.D.", "udp:20595", "朋友：多人游戏 → 加入游戏 → 输入 127.0.0.1:20595", false, "pyrogenesis"),
            new Preset("Battle for Wesnoth", "tcp:15000", "朋友：多人游戏 → 连接服务器 → 127.0.0.1:15000", false, "wesnoth"),
            new Preset("SuperTuxKart", "udp:2757", "朋友：多人游戏 → 加入服务器 → 127.0.0.1:2757", false, "supertuxkart"),
            new Preset("Hedgewars", "udp:46631", "朋友：创建/加入局域网游戏 → 127.0.0.1", false, "hedgewars"),
            new Preset("Beyond All Reason", "udp:8452", "朋友：多人游戏 → 直接连接 → 127.0.0.1:8452", false, "spring,springlobby"),
            new Preset("Counter-Strike 2 / CS:GO", "udp:27015", "朋友：控制台 connect 127.0.0.1:27015（或局域网列表刷新）", false, "cs2,csgo"),
            new Preset("Team Fortress 2", "udp:27015", "朋友：控制台 connect 127.0.0.1:27015", false, "tf_win64", "Team Fortress"),
            new Preset("Counter-Strike: Source", "udp:27015", "朋友：控制台 connect 127.0.0.1:27015", false, "hl2", "Counter-Strike"),
            new Preset("Portal 2", "udp:27015", "朋友：控制台 connect 127.0.0.1:27015", false, "portal2"),
            new Preset("No More Room in Hell", "udp:27015", "朋友：控制台 connect 127.0.0.1:27015", false, "nmrih"),
            new Preset("Zombie Panic! Source", "udp:27015", "朋友：控制台 connect 127.0.0.1:27015", false, "zps"),
            new Preset("Insurgency (2014)", "udp:27015", "朋友：控制台 connect 127.0.0.1:27015", false, "insurgency"),
            new Preset("Day of Defeat: Source", "udp:27015", "朋友：控制台 connect 127.0.0.1:27015", false, "hl2", "Day of Defeat"),
            new Preset("Alien Swarm: Reactive Drop", "udp:27015", "朋友：控制台 connect 127.0.0.1:27015", false, "swarm,reactivedrop"),
            new Preset("Mount & Blade: Warband", "udp:7240", "朋友：多人游戏 → 加入游戏 → 输入 127.0.0.1:7240", false, "mb_warband"),
            new Preset("Borderlands 3", "udp:7777", "朋友：加入游戏 → 局域网 → 搜索 127.0.0.1", false, "Borderlands3"),
            new Preset("Tiny Tina's Wonderlands", "udp:7777", "朋友：加入游戏 → 局域网 → 搜索 127.0.0.1", false, "Wonderlands"),
            new Preset("Borderlands: The Pre-Sequel", "udp:7777", "朋友：局域网游戏 → 搜索 127.0.0.1", false, "BorderlandsPreSequel"),
            new Preset("Halo: Combat Evolved", "udp:2302", "朋友：多人游戏 → 加入局域网游戏 → 127.0.0.1:2302", false, "halo,HaloEP"),
            new Preset("Call of Duty 4: Modern Warfare", "udp:28960", "朋友：控制台 connect 127.0.0.1:28960", false, "iw3mp"),
            new Preset("Call of Duty: Modern Warfare 2", "udp:28960", "朋友：控制台 connect 127.0.0.1:28960", false, "iw4mp"),
            new Preset("Call of Duty: World at War", "udp:28960", "朋友：控制台 connect 127.0.0.1:28960", false, "iw5mp"),
            new Preset("Assetto Corsa", "tcp:9600,udp:9600", "朋友：内容管理器 → 在线 → 局域网 → 输入 127.0.0.1:9600", false, "acs,AssettoCorsa"),
            new Preset("Assetto Corsa Competizione", "tcp:9231,udp:9231", "朋友：多人游戏 → 局域网 → 输入 127.0.0.1:9231", false, "AC2-Win64-Shipping"),
            new Preset("DCS World", "tcp:10308,udp:10308", "朋友：多人游戏 → 加入服务器 → 127.0.0.1:10308", false, "DCS"),
            new Preset("Farming Simulator 22", "udp:10823", "朋友：多人游戏 → 加入游戏 → 输入 127.0.0.1:10823", false, "FarmingSimulator2022"),
            new Preset("Farming Simulator 25", "udp:10823", "朋友：多人游戏 → 加入游戏 → 输入 127.0.0.1:10823", false, "FarmingSimulator2025"),
            new Preset("Farming Simulator 19", "udp:10823", "朋友：多人游戏 → 加入游戏 → 输入 127.0.0.1:10823", false, "FarmingSimulator2019"),
            new Preset("Farming Simulator 17", "udp:10823", "朋友：多人游戏 → 加入游戏 → 输入 127.0.0.1:10823", false, "FarmingSimulator2017"),
            new Preset("Green Hell", "udp:8766,udp:27015", "朋友：多人游戏 → 加入 → 输入 127.0.0.1", false, "GH-Win64-Shipping,GreenHell"),
            new Preset("Icarus", "udp:17777", "朋友：加入游戏 → 输入 127.0.0.1:17777", false, "Icarus-Win64-Shipping"),
            new Preset("Avorion", "udp:27015,udp:27020", "朋友：加入游戏 → 输入 127.0.0.1", false, "Avorion"),
            new Preset("Empyrion - Galactic Survival", "udp:30000", "朋友：加入游戏 → 输入 127.0.0.1:30000", false, "EmpyrionLauncher,Empyrion"),
            new Preset("Scrap Mechanic", "udp:27015", "朋友：加入游戏 → 输入 127.0.0.1:27015", false, "ScrapMechanic"),
            new Preset("Stationeers", "udp:27017", "朋友：多人游戏 → 加入 → 输入 127.0.0.1:27017", false, "Stationeers"),
            new Preset("Northgard", "udp:6400", "朋友：多人游戏 → 加入游戏 → 输入 127.0.0.1:6400", false, "Northgard"),
            new Preset("Civilization V", "tcp:27015,udp:27015", "朋友：多人游戏 → 局域网 → 刷新列表或连接 127.0.0.1", false, "CivilizationV_DX11,CivilizationV"),
            new Preset("BeamNG.drive", "udp:30814", "朋友：多人游戏 → 直接连接 → 127.0.0.1:30814", false, "BeamNG.drive"),
            new Preset("Wreckfest", "udp:42000", "朋友：多人游戏 → 加入服务器 → 127.0.0.1:42000", false, "Wreckfest_x64,Wreckfest"),
            new Preset("rFactor 2", "udp:34297", "朋友：多人游戏 → 直接连接 → 127.0.0.1:34297", false, "rFactor2"),
            new Preset("Automobilista 2", "udp:9000", "朋友：多人游戏 → 直接连接 → 127.0.0.1:9000", false, "AMS2AVX,AMS2"),
            new Preset("Euro Truck Simulator 2 / American Truck Simulator", "udp:27015", "朋友：车队模式 → 加入 → 127.0.0.1（以实际端口为准）", false, "eurotrucks2,amtrucks"),
            new Preset("Project CARS 2", "udp:27015", "朋友：多人游戏 → 直接连接 → 127.0.0.1:27015", false, "pCARS2AVX,pCARS2"),
            new Preset("Battlefield 1942", "udp:14567", "朋友：多人游戏 → 局域网 → 输入 127.0.0.1:14567", false, "bf1942"),
            new Preset("Battlefield 2", "udp:16567", "朋友：多人游戏 → 局域网 → 输入 127.0.0.1:16567", false, "bf2"),
            new Preset("Star Wars: Battlefront II (2005)", "udp:3658", "朋友：多人游戏 → 局域网 → 输入 127.0.0.1:3658", false, "BattlefrontII"),
            new Preset("Medal of Honor: Allied Assault", "udp:12203", "朋友：多人游戏 → 局域网 → 输入 127.0.0.1:12203", false, "mohaa"),
            new Preset("Return to Castle Wolfenstein", "udp:27960", "朋友：控制台 connect 127.0.0.1:27960", false, "wolfmp,WolfET")        });
        /// <summary>内置预设 + 云端缓存合并后的当前列表；第 0 项固定为「自定义」，界面与检测逻辑都读这里。</summary>
        public static readonly List<Preset> All = new List<Preset>();

        // 进程名精确匹配表（不含窗口标题要求的预设）
        static readonly Dictionary<string, int> exeMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        // 需要同时看窗口标题的预设（javaw/java → Minecraft、hl2 → Garry's Mod）
        static readonly List<int> titleWatch = new List<int>();

        static Presets()
        {
            ReloadCloud();
        }

        /// <summary>重新合并内置预设与 %APPDATA%\\PlayLink\\presets_cloud.txt 的云端预设（同名覆盖，新名称追加），并重建进程名索引。</summary>
        public static void ReloadCloud()
        {
            All.Clear();
            All.AddRange(Builtin);
            try
            {
                List<Preset> cloud = PresetCloud.LoadCached();
                for (int ci = 0; ci < cloud.Count; ci++)
                {
                    Preset cp = cloud[ci];
                    if (string.IsNullOrEmpty(cp.Name) || cp.Name == "自定义（手动填端口）") continue;
                    int idx = -1;
                    for (int i = 1; i < All.Count; i++)
                        if (string.Equals(All[i].Name, cp.Name, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
                    if (idx >= 0) All[idx] = cp; else All.Add(cp);
                }
            }
            catch { }
            ApplySavedOrder();
        }

        /// <summary>按 %APPDATA%\PlayLink\preset_order.txt 里保存的顺序重排预设（第 0 项「自定义」始终固定），并重建索引。</summary>
        public static void ApplySavedOrder()
        {
            try
            {
                string[] order = Settings.LoadPresetOrder();
                if (order.Length > 0 && All.Count > 1)
                {
                    List<Preset> src = new List<Preset>(All);
                    List<Preset> dst = new List<Preset>();
                    dst.Add(src[0]);
                    for (int oi = 0; oi < order.Length; oi++)
                    {
                        for (int i = 1; i < src.Count; i++)
                        {
                            if (src[i] != null && string.Equals(src[i].Name, order[oi], StringComparison.OrdinalIgnoreCase))
                            {
                                dst.Add(src[i]); src[i] = null; break;
                            }
                        }
                    }
                    for (int i = 1; i < src.Count; i++) if (src[i] != null) dst.Add(src[i]);
                    All.Clear(); All.AddRange(dst);
                }
            }
            catch { }
            RebuildIndex();
        }

        /// <summary>保存新的预设名称顺序（不含第 0 项「自定义」）并立即重排。</summary>
        public static void SaveOrder(List<string> names)
        {
            try
            {
                List<string> r = new List<string>();
                foreach (string n in names)
                {
                    if (!string.IsNullOrEmpty(n) && n != All[0].Name) r.Add(n);
                }
                Settings.SavePresetOrder(r.ToArray());
            }
            catch { }
            RebuildIndex();
        }

        static void RebuildIndex()
        {
            exeMap.Clear();
            titleWatch.Clear();
            for (int i = 1; i < All.Count; i++)
            {
                Preset ps = All[i];
                if (ps.Exes.Length == 0) continue;
                if (ps.TitleKey.Length > 0) { titleWatch.Add(i); continue; }
                foreach (string ex in ps.Exes)
                {
                    if (!exeMap.ContainsKey(ex)) exeMap[ex] = i;
                }
            }
        }

        public static int CloudPresetCount()
        {
            try { return PresetCloud.LoadCached().Count; } catch { return 0; }
        }

        public static int BuiltinPresetCount { get { return Builtin.Count - 1; } }

        /// <summary>扫描当前运行的进程，找出已支持的游戏预设；未找到返回 null。</summary>
        public static Preset DetectRunning(out string desc, out int index)
        {
            int pid;
            return DetectRunning(out desc, out index, out pid);
        }

        /// <summary>扫描当前运行的进程，找出已支持的游戏预设，并返回该游戏进程的 PID（用于读取它实际监听的端口）。</summary>
        public static Preset DetectRunning(out string desc, out int index, out int pid)
        {
            desc = null; index = -1; pid = 0;
            Process[] procs;
            try { procs = Process.GetProcesses(); } catch { return null; }
            Preset found = null; string foundDesc = null; int foundIdx = -1;
            try
            {
                for (int pi = 0; pi < procs.Length && found == null; pi++)
                {
                    Process p = procs[pi];
                    string pname;
                    try { pname = p.ProcessName; } catch { continue; }
                    if (string.IsNullOrEmpty(pname)) continue;
                    int idx;
                    if (exeMap.TryGetValue(pname, out idx))
                    {
                        Preset ps = All[idx];
                        string title = SafeTitle(p);
                        found = ps; foundIdx = idx;
                        try { pid = p.Id; } catch { }
                        foundDesc = pname + ".exe" + (title.Length > 0 ? "（" + title + "）" : "");
                        break;
                    }
                    for (int ti = 0; ti < titleWatch.Count; ti++)
                    {
                        Preset ps = All[titleWatch[ti]];
                        bool nameOk = false;
                        for (int e = 0; e < ps.Exes.Length; e++)
                            if (string.Equals(ps.Exes[e], pname, StringComparison.OrdinalIgnoreCase)) { nameOk = true; break; }
                        if (!nameOk) continue;
                        string title = SafeTitle(p);
                        if (title.Length == 0) continue;
                        if (title.IndexOf(ps.TitleKey, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        found = ps; foundIdx = titleWatch[ti];
                        try { pid = p.Id; } catch { }
                        foundDesc = pname + ".exe（" + title + "）";
                        break;
                    }
                }
            }
            finally
            {
                for (int i = 0; i < procs.Length; i++) { try { procs[i].Dispose(); } catch { } }
            }
            desc = foundDesc; index = foundIdx;
            return found;
        }

        static string SafeTitle(Process p)
        {
            try { return p.MainWindowTitle ?? ""; } catch { return ""; }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct RECT { public int L, T, R, B; }

        // 明显不是游戏的程序（浏览器 / 聊天 / 开发工具 / 办公软件），避免把它们的监听端口当成游戏端口
        static readonly HashSet<string> notGame = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "explorer", "chrome", "msedge", "firefox", "opera", "brave", "iexplore", "360se", "360chrome", "qqbrowser",
            "wechat", "weixin", "qq", "tim", "dingtalk", "feishu", "lark", "doubao", "telegram", "discord", "slack", "zoom",
            "steam", "steamwebhelper", "epicgameslauncher", "eadesktop", "galaxyclient", "uplay", "ubisoftconnect",
            "code", "devenv", "notepad", "notepad++", "sublime_text", "idea64", "pycharm64", "webstorm64", "goland64",
            "powershell", "pwsh", "cmd", "windowsterminal", "conhost", "taskmgr", "regedit", "mmc", "wsl",
            "excel", "winword", "powerpnt", "wps", "et", "wpp", "acrobat", "acrord32", "foxitreader", "sumatrapdf",
            "playlink", "obs64", "obs32", "vlc", "potplayermini64", "wmplayer", "musicbee", "spotify"
        };

        /// <summary>已知预设都匹配不上时的兜底：找一个「像游戏」的窗口进程（有正常窗口、在游戏目录，或窗口够大），
        /// 把它实际监听的端口当成游戏端口（未收录的游戏）。识别不到返回 null。</summary>
        public static string DetectUnknownGame(out int pid, out List<PortMap> ports)
        {
            pid = 0; ports = new List<PortMap>();
            Process[] procs;
            try { procs = Process.GetProcesses(); } catch { return null; }
            int self;
            try { self = Process.GetCurrentProcess().Id; } catch { self = -1; }
            int bestScore = -1;
            string bestDesc = null; int bestPid = 0; List<PortMap> bestPorts = null;
            try
            {
                for (int i = 0; i < procs.Length; i++)
                {
                    Process p = procs[i];
                    if (p.Id == self) continue;
                    string pname;
                    try { pname = p.ProcessName; } catch { continue; }
                    if (string.IsNullOrEmpty(pname) || notGame.Contains(pname)) continue;
                    IntPtr hwnd;
                    try { hwnd = p.MainWindowHandle; } catch { continue; }
                    if (hwnd == IntPtr.Zero) continue;
                    string title = SafeTitle(p);
                    if (title.Length == 0) continue;

                    string path = "";
                    try { path = p.MainModule.FileName ?? ""; } catch { }
                    bool gameDir = LooksLikeGamePath(path);
                    int area = 0;
                    RECT r;
                    if (GetWindowRect(hwnd, out r))
                    {
                        int w = r.R - r.L, hgt = r.B - r.T;
                        if (w > 0 && hgt > 0) area = w * hgt;
                    }
                    // 既不在游戏目录、窗口又不大 → 不认为是游戏（避免把后台工具当成游戏）
                    if (!gameDir && area < 640 * 400) continue;
                    int score = (gameDir ? 100000000 : 0) + area;
                    if (score <= bestScore) continue;
                    List<PortMap> ps = NetPorts.ForProcess(p.Id);
                    if (ps.Count == 0) continue;
                    bestScore = score; bestPid = p.Id; bestPorts = ps;
                    bestDesc = pname + ".exe（" + title + "）";
                }
            }
            finally
            {
                for (int i = 0; i < procs.Length; i++) { try { procs[i].Dispose(); } catch { } }
            }
            if (bestDesc == null) return null;
            pid = bestPid; ports = bestPorts;
            return bestDesc;
        }

        static bool LooksLikeGamePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string s = path.ToLowerInvariant();
            return s.IndexOf("steamapps\\common") >= 0 || s.IndexOf("steamapps/common") >= 0
                || s.IndexOf("epic games") >= 0 || s.IndexOf("\\games\\") >= 0 || s.IndexOf("/games/") >= 0
                || s.IndexOf("gog galaxy") >= 0 || s.IndexOf("\\gog games\\") >= 0 || s.IndexOf("itch") >= 0
                || s.IndexOf("\\xboxgames\\") >= 0 || s.IndexOf("wegameapps") >= 0;
        }

        public static string TableText()
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.AppendLine("常见联机游戏端口预设（房主页面选择后会直接填入端口，可再手动修改）");
            sb.AppendLine("────────────────────────────────────────────────────────");
            foreach (Preset p in All)
            {
                if (p.Ports.Length == 0) continue;
                sb.AppendLine("● " + p.Name);
                sb.AppendLine("    端口: " + p.Ports);
                sb.AppendLine("    提示: " + p.Tip);
                if (p.NeedVnic) sb.AppendLine("    注意: 建议启用「虚拟网卡」（选中该预设会自动勾选，双方都要勾）");
                sb.AppendLine();
            }
            sb.AppendLine("说明：不同游戏版本 / 模组 / 服务器配置的端口可能不同。");
            sb.AppendLine("程序会自动读取运行中游戏实际监听的端口：与预设一致就不动，不一致会自动改成实际端口；");
            sb.AppendLine("没有预设的游戏（自定义）也会自动填上实际端口。游戏内改过端口时以自动读取的结果为准，也可手动填写。");
            return sb.ToString();
        }
    }
}