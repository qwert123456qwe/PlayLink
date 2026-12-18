using System;
using System.Collections.Generic;

namespace PlayLink
{
    // 预设显示名/搜索别名：保持预设主键名不变，界面与搜索同时支持中文和英文
    static class PresetAliases
    {
        static readonly Dictionary<string, string> Map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "求生之路2 / 起源引擎游戏", "求生之路2 / 起源引擎游戏 Left 4 Dead 2 / Source" },
            { "Garry's Mod", "盖瑞模组 Garry's Mod" },
            { "DayZ", "僵尸末日 DayZ" },
            { "FiveM（GTA5 联机平台）", "GTA5 联机平台 FiveM" },
            { "OpenTTD（运输大亨）", "运输大亨 OpenTTD" },
            { "反恐精英1.6 / 半条命（GoldSrc 引擎）", "反恐精英1.6 / 半条命 Counter-Strike 1.6 / Half-Life（GoldSrc）" },
            { "Among Us（太空狼人杀）", "太空狼人杀 Among Us" },
            { "Teeworlds（DDNet 等）", "青蛙大乱斗 Teeworlds（DDNet 等）" },
            { "Xonotic", "科幻竞技 Xonotic" },
            { "OpenRA（命令与征服/红警开源版）", "命令与征服/红警开源版 OpenRA" },
            { "tModLoader（泰拉瑞亚模组版）", "泰拉瑞亚模组版 tModLoader" },
            { "Sven Co-op（半条命联机模组）", "半条命联机模组 Sven Co-op" },
            { "Vintage Story", "复古物语 Vintage Story" },
            { "Necesse", "沙盒生存 Necesse" },
            { "Portal Knights", "传送门骑士 Portal Knights" },
            { "StarCraft: Brood War / Remastered", "星际争霸：母巢之战 / 重制版 StarCraft: Brood War / Remastered" },
            { "Warcraft II: Battle.net Edition", "魔兽争霸II：战网版 Warcraft II: Battle.net Edition" },
            { "Star Wars Jedi Knight: Jedi Academy", "星球大战 绝地武士：绝地学院 Star Wars Jedi Knight: Jedi Academy" },
            { "Quake III Arena", "雷神之锤3：竞技场 Quake III Arena" },
            { "Quake Live", "雷神之锤 Live Quake Live" },
            { "Wolfenstein: Enemy Territory", "重返德军总部：敌方领土 Wolfenstein: Enemy Territory" },
            { "Unreal Tournament 2004", "虚幻竞技场2004 Unreal Tournament 2004" },
            { "Unreal Tournament 3", "虚幻竞技场3 Unreal Tournament 3" },
            { "Unreal Tournament (UT99)", "虚幻竞技场（UT99） Unreal Tournament" },
            { "Zandronum (Doom 联机)", "毁灭战士联机 Zandronum (Doom)" },
            { "AssaultCube", "突击立方 AssaultCube" },
            { "Warsow", "竞技射击 Warsow" },
            { "Sauerbraten (Cube 2)", "方块竞技场 Sauerbraten (Cube 2)" },
            { "0 A.D.", "公元元年 0 A.D." },
            { "Battle for Wesnoth", "韦诺之战 Battle for Wesnoth" },
            { "SuperTuxKart", "超级企鹅卡丁车 SuperTuxKart" },
            { "Hedgewars", "刺猬大战 Hedgewars" },
            { "Beyond All Reason", "超越理性 Beyond All Reason" },
            { "Counter-Strike 2 / CS:GO", "反恐精英2 / CS:GO Counter-Strike 2" },
            { "Team Fortress 2", "军团要塞2 Team Fortress 2" },
            { "Counter-Strike: Source", "反恐精英：起源 Counter-Strike: Source" },
            { "Portal 2", "传送门2 Portal 2" },
            { "No More Room in Hell", "地狱已满 No More Room in Hell" },
            { "Zombie Panic! Source", "僵尸恐慌：起源 Zombie Panic! Source" },
            { "Insurgency (2014)", "叛乱 Insurgency (2014)" },
            { "Day of Defeat: Source", "胜利之日：起源 Day of Defeat: Source" },
            { "Alien Swarm: Reactive Drop", "异形丛生：反应坠落 Alien Swarm: Reactive Drop" },
            { "Mount & Blade: Warband", "骑马与砍杀：战团 Mount & Blade: Warband" },
            { "Borderlands 3", "无主之地3 Borderlands 3" },
            { "Tiny Tina's Wonderlands", "小缇娜的奇幻之地 Tiny Tina's Wonderlands" },
            { "Borderlands: The Pre-Sequel", "无主之地：前传 Borderlands: The Pre-Sequel" },
            { "Halo: Combat Evolved", "光环：战斗进化 Halo: Combat Evolved" },
            { "Call of Duty 4: Modern Warfare", "使命召唤4：现代战争 Call of Duty 4: Modern Warfare" },
            { "Call of Duty: Modern Warfare 2", "使命召唤：现代战争2 Call of Duty: Modern Warfare 2" },
            { "Call of Duty: World at War", "使命召唤：战争世界 Call of Duty: World at War" },
            { "Assetto Corsa", "神力科莎 Assetto Corsa" },
            { "Assetto Corsa Competizione", "神力科莎：竞技版 Assetto Corsa Competizione" },
            { "DCS World", "数字战斗模拟世界 DCS World" },
            { "Farming Simulator 22", "模拟农场22 Farming Simulator 22" },
            { "Farming Simulator 25", "模拟农场25 Farming Simulator 25" },
            { "Farming Simulator 19", "模拟农场19 Farming Simulator 19" },
            { "Farming Simulator 17", "模拟农场17 Farming Simulator 17" },
            { "Green Hell", "绿色地狱 Green Hell" },
            { "Icarus", "翼星求生 Icarus" },
            { "Avorion", "阿沃里恩 Avorion" },
            { "Empyrion - Galactic Survival", "帝国霸业：银河生存 Empyrion - Galactic Survival" },
            { "Scrap Mechanic", "废品机械师 Scrap Mechanic" },
            { "Stationeers", "空间站建造者 Stationeers" },
            { "Northgard", "北加尔 Northgard" },
            { "Civilization V", "文明5 Civilization V" },
            { "BeamNG.drive", "车祸模拟器 BeamNG.drive" },
            { "Wreckfest", "撞车嘉年华 Wreckfest" },
            { "rFactor 2", "赛车模拟 rFactor 2" },
            { "Automobilista 2", "赛车模拟 Automobilista 2" },
            { "Euro Truck Simulator 2 / American Truck Simulator", "欧洲卡车模拟2 / 美国卡车模拟 Euro Truck Simulator 2 / American Truck Simulator" },
            { "Project CARS 2", "赛车计划2 Project CARS 2" },
            { "Battlefield 1942", "战地1942 Battlefield 1942" },
            { "Battlefield 2", "战地2 Battlefield 2" },
            { "Star Wars: Battlefront II (2005)", "星球大战：前线II（2005） Star Wars: Battlefront II" },
            { "Medal of Honor: Allied Assault", "荣誉勋章：联合袭击 Medal of Honor: Allied Assault" },
            { "Return to Castle Wolfenstein", "重返德军总部 Return to Castle Wolfenstein" },        };

        public static string DisplayName(string key)
        {
            string v;
            return (!string.IsNullOrEmpty(key) && Map.TryGetValue(key, out v)) ? v : (key ?? "");
        }

        public static bool Matches(string key, string query)
        {
            if (string.IsNullOrEmpty(query)) return true;
            if (!string.IsNullOrEmpty(key) && key.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            string d = DisplayName(key);
            return d.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}