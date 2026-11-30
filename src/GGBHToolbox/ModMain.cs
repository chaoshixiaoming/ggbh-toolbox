using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using MelonLoader;
using UnityEngine;

[assembly: MelonInfo(typeof(GGBHToolbox.Toolbox), "八荒工具箱", "2.20.0", "dsh")]
[assembly: MelonGame(null, null)]

namespace GGBHToolbox
{
    /// <summary>
    /// 八荒工具箱 v2.0
    /// 左边：游戏内热键；右边：本机 HTTP 服务，给「八荒控制台.html」用。
    /// 所有改数值的操作都通过队列回到主线程执行，HTTP 线程绝不直接碰 IL2CPP 对象。
    /// </summary>
    public class Toolbox : MelonMod
    {
        private const string TAG = "[八荒工具箱] ";
        private const string VERSION = "2.20.0";
        private const int PORT = 47653;
        private const int MONEY_ADD = 100000;
        private const int EXP_ADD = 5000;
        private const int BASIS_ADD = 10;

        private static bool _enabled = true;
        private static bool _autoFill;
        private static int _statusTick;
        private static int _hotkeyPause;              // >0 时暂停热键（网页正在操作）
        private static volatile string _statusJson = "{\"inWorld\":false}";

        private static readonly ConcurrentQueue<string> _cmds = new ConcurrentQueue<string>();
        private static TcpListener _listener;
        private static volatile bool _serverRunning;

        // 武技列表缓存（在主线程构建一次，供 HTTP 线程读取）
        private static volatile string _skillsJson;
        private static int _skillsTry;

        // 道具/材料列表缓存
        private static volatile string _itemsJson;
        private static volatile string _itemTypesJson;
        private static volatile bool _wantItems;
        private static Dictionary<int, string> _typeNameCache;
        private static Dictionary<int, string> _typeGroupCache;

        // 下次突破材料（按当前境界缓存）
        private static string _matJson = "[]";
        private static int _matGrade = -1;
        private static readonly List<int> _matIds = new List<int>();

        // 伴侣列表缓存
        private static volatile string _partnersJson = "[]";
        private static volatile bool _wantPartners;

        // NPC 名册缓存（用于搜索后设为道侣）
        private static volatile string _npcsJson;
        private static volatile bool _wantNpcs;

        // 宗门状态缓存
        private static volatile string _schoolJson = "{\"inSchool\":false}";
        private static volatile bool _wantSchool;

        // 气运：当前列表 + 全量池
        private static volatile string _lucksJson = "[]";
        private static volatile bool _wantLucks;
        private static volatile string _luckPoolJson;
        private static volatile bool _wantLuckPool;

        // ---------------- 生命周期 ----------------

        public override void OnApplicationStart()
        {
            StartServer();
            MelonLogger.Msg("已加载 v" + VERSION + "，网页控制台: http://127.0.0.1:" + PORT + "/");

            try
            {
                HarmonyLib.Harmony h = new HarmonyLib.Harmony("dsh.ggbh.reward100");
                var mi = AccessTools.Method(typeof(ConfGameItemReward), "GetItems", new Type[] { typeof(int), typeof(WorldUnitBase) });
                if (mi == null)
                {
                    MelonLogger.Warning("找不到 ConfGameItemReward.GetItems，掉落百分百不可用");
                }
                else
                {
                    // 该补丁会让 GetItems 每次返回 20 条，调用频率高时会卡死（实测过），已停用。
                    MelonLogger.Msg("掉落百分百补丁已停用（改用战后直接发奖励）");
                }
            }
            catch (Exception e)
            {
                MelonLogger.Error("掉落补丁挂载失败: " + e.Message);
            }
            // 双击传送改为直接读 SceneType.map.world.curSelectPoint，
            // 不再依赖 Harmony 注入（IL2CPP 下给 Vector2Int 参数的方法挂 Postfix 会失败）。
        }

        public override void OnApplicationQuit()
        {
            _serverRunning = false;
            try { if (_listener != null) _listener.Stop(); } catch (Exception) { }
        }

        public override void OnUpdate()
        {
            try
            {
                DrainCommands();
                UpdateStatus();
                if (_wantItems && _itemsJson == null) TryBuildItems();
                if (_wantPartners) { _wantPartners = false; RebuildPartners(); }
                if (_wantNpcs && _npcsJson == null) TryBuildNpcs();
                if (_wantSchool) { _wantSchool = false; RebuildSchool(); }
                if (_wantLucks) { _wantLucks = false; RebuildLucks(); }
                if (_wantLuckPool && _luckPoolJson == null) TryBuildLuckPool();
                if (_wantDrop) { _wantDrop = false; RebuildDropRates(); }

                EnsureBattleHook();
                if (_noCd && Time.unscaledTime - _lastNoCdApply >= 0.2f)
                {
                    _lastNoCdApply = Time.unscaledTime;
                    ApplyNoCd();
                }
                if (_autoAttack && Time.unscaledTime - _lastAutoAtk >= _autoInterval)
                {
                    _lastAutoAtk = Time.unscaledTime;
                    TryAutoAttack();
                }
                HandleMapDoubleClick();

                if (_hotkeyPause > 0) { _hotkeyPause--; return; }
                HandleAlwaysKeys();          // 总开关和帮助：任何时候都要响应
                if (_enabled) HandleFeatureKeys();
                if (_autoFill) AutoFill();
            }
            catch (Exception e)
            {
                MelonLogger.Error("OnUpdate 异常: " + e.Message);
            }
        }

        // ---------------- 热键 ----------------

        /// <summary>
        /// 始终可用的按键。总开关不能自己把自己关在门外——
        /// 之前 Ins 关闭后 HandleHotkeys 整个被 if(_enabled) 跳过，导致再也开不回来。
        /// </summary>
        private static void HandleAlwaysKeys()
        {
            if (Input.GetKeyDown(KeyCode.F8))
            {
                OpenConsole();
                Tip("正在打开网页控制台…");
                return;
            }

            if (Input.GetKeyDown(KeyCode.Insert))
            {
                _enabled = !_enabled;
                Tip(_enabled ? "热键已开启" : "热键已关闭（Ins 恢复）");
                MelonLogger.Msg("热键 = " + (_enabled ? "开" : "关"));
                return;
            }

            if (Input.GetKeyDown(KeyCode.F9))
            {
                Tip("F8打开控制台 F1回满 F2灵石 F3修为 F4资质 F5状态 F10突破 Ins开关");
            }
        }

        /// <summary>
        /// 用默认浏览器打开网页控制台。
        /// 先试 ShellExecute，不行再退回 cmd start，最后退到直接开 html 文件。
        /// </summary>
        private static void OpenConsole()
        {
            string url = "http://127.0.0.1:" + PORT + "/";

            try
            {
                System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo(url);
                psi.UseShellExecute = true;
                System.Diagnostics.Process.Start(psi);
                return;
            }
            catch (Exception e)
            {
                MelonLogger.Warning("打开浏览器失败(ShellExecute): " + e.Message);
            }

            try
            {
                System.Diagnostics.Process.Start("cmd", "/c start \"\" \"" + url + "\"");
                return;
            }
            catch (Exception e)
            {
                MelonLogger.Warning("打开浏览器失败(cmd start): " + e.Message);
            }

            try
            {
                string file = Path.Combine(Directory.GetCurrentDirectory(), "Mods", "八荒控制台.html");
                if (File.Exists(file)) System.Diagnostics.Process.Start(file);
            }
            catch (Exception e)
            {
                MelonLogger.Error("打开控制台完全失败: " + e.Message);
                Tip("打开失败，请手动访问 " + url);
            }
        }

        /// <summary>功能键，受总开关控制</summary>
        private static void HandleFeatureKeys()
        {
            if (Input.GetKeyDown(KeyCode.F1)) HealAll();
            else if (Input.GetKeyDown(KeyCode.F2)) AddMoney(MONEY_ADD);
            else if (Input.GetKeyDown(KeyCode.F3)) AddExp(EXP_ADD);
            else if (Input.GetKeyDown(KeyCode.F4)) AddBasis(BASIS_ADD);
            else if (Input.GetKeyDown(KeyCode.F5)) Tip(StatusText());
            else if (Input.GetKeyDown(KeyCode.F10)) BreakThrough();
        }

        // ---------------- 指令队列（主线程执行）----------------

        private static void DrainCommands()
        {
            string cmd;
            int guard = 0;
            while (_cmds.TryDequeue(out cmd) && guard++ < 8)
            {
                Execute(cmd);
            }
        }

        private static void Execute(string cmd)
        {
            string name, a1, a2;
            SplitCmd(cmd, out name, out a1, out a2);
            int n = ParseInt(a1, 0);

            switch (name)
            {
                case "heal": HealAll(); break;
                case "money": AddMoney(n > 0 ? n : MONEY_ADD); break;
                case "exp": AddExp(n > 0 ? n : EXP_ADD); break;
                case "basis": AddBasis(n > 0 ? n : BASIS_ADD); break;
                case "breakthrough": BreakThrough(); break;
                case "lifespan": AddLifespan(n > 0 ? n : 10000); break;
                case "learn": LearnMartial(n); break;
                case "book": GiveMartialBook(n); break;
                case "item": GiveItem(n, ParseInt(a2, 1)); break;
                case "upmat": GiveAllMat(); break;
                case "intim": SetPartnerIntim(a1, ParseInt(a2, 0)); break;
                case "npexp": AddPartnerExp(a1, ParseInt(a2, 1000)); break;
                case "marry": MarryUnit(a1, a2); break;
                case "school": SchoolAction(a1, ParseInt(a2, 0)); break;
                case "luckadd": LuckAdd(n); break;
                case "luckdel": LuckDel(n); break;
                case "luckcustom": LuckCustom(a1, a2); break;
                case "unlockmap": UnlockMap(); break;
                case "dropmax": DropMax(); break;
                case "luckup": AddLuck(n); break;
                case "reward100": ToggleReward100(n); break;
                case "battleloot": ToggleBattleLoot(n); break;
                case "bagsize": SetBagSize(n); break;
                case "cleanbag": CleanBag(n); break;
                case "cleanbag2": CleanBagEx(a1); break;
                case "autoattack": ToggleAutoAttack(n); break;
                case "nocd": ToggleNoCd(n); break;
                case "droprestore": DropRestore(); break;
                case "tp": Teleport(n, ParseInt(a2, 0)); break;
                case "autofill": _autoFill = a1 == "1"; Tip(_autoFill ? "自动补满：开" : "自动补满：关"); break;
                case "hotkeys": _enabled = a1 == "1"; break;
                default: MelonLogger.Warning("未知指令: " + name); break;
            }
        }

        // ---------------- 功能 ----------------

        private static void HealAll()
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) { Tip("还没有进入存档"); return; }

            WorldUnitDynData d = u.data.dynUnitData;
            d.hp.baseValue = d.hpMax.value;
            d.mp.baseValue = d.mpMax.value;
            d.sp.baseValue = d.spMax.value;
            d.dp.baseValue = d.dpMax.value;
            d.health.baseValue = d.healthMax.value;
            d.energy.baseValue = d.energyMax.value;
            d.mood.baseValue = d.moodMax.value;

            Tip("已回满气血/灵力/体力/精力/心情");
        }

        private static void AutoFill()
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) return;

            WorldUnitDynData d = u.data.dynUnitData;
            if (d.hp.value < d.hpMax.value) d.hp.baseValue = d.hpMax.value;
            if (d.mp.value < d.mpMax.value) d.mp.baseValue = d.mpMax.value;
            if (d.energy.value < d.energyMax.value) d.energy.baseValue = d.energyMax.value;
            if (d.mood.value < d.moodMax.value) d.mood.baseValue = d.moodMax.value;
        }

        private static void AddMoney(int n)
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) { Tip("还没有进入存档"); return; }
            u.data.RewardPropMoney(n);
            Tip("灵石 +" + n);
        }

        private static void AddExp(int n)
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) { Tip("还没有进入存档"); return; }
            u.data.unitData.propertyData.AddExp(n);
            Tip("修为 +" + n);
        }

        private static void AddBasis(int n)
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) { Tip("还没有进入存档"); return; }

            WorldUnitDynData d = u.data.dynUnitData;
            DynInt[] list = new DynInt[]
            {
                d.basisFire, d.basisFroze, d.basisThunder, d.basisWind, d.basisEarth, d.basisWood,
                d.basisBlade, d.basisSpear, d.basisSword, d.basisFist, d.basisPalm, d.basisFinger,
                d.talent
            };
            for (int i = 0; i < list.Length; i++)
                if (list[i] != null) list[i].baseValue = list[i].value + n;

            Tip("全灵根/武技资质/悟性 +" + n);
        }

        private static void AddLifespan(int n)
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) { Tip("还没有进入存档"); return; }
            u.data.dynUnitData.life.baseValue = u.data.dynUnitData.life.value + n;
            Tip("寿元 +" + n);
        }

        /// <summary>
        /// 突破当前瓶颈。走官方剧情命令 gradePhaseUp_0，成功率、材料、动画都由游戏自己处理。
        /// </summary>
        private static void BreakThrough()
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) { Tip("还没有进入存档"); return; }

            DramaFunctionTool.OptionsFunction("gradePhaseUp_0", new DramaFunctionData(u));
            Tip("已尝试突破（是否成功由游戏判定）");
        }

        /// <summary>
        /// 直接学会一本武技/灵技/身法/心法/绝技（不消耗背包里的秘籍）。
        /// </summary>
        private static void LearnMartial(int skillId)
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) { Tip("还没有进入存档"); return; }
            if (skillId <= 0) { Tip("武技 ID 无效"); return; }

            ConfItemSkillItem conf = g.conf.itemSkill.GetItem(skillId);
            if (conf == null) { Tip("没有这个武技 ID：" + skillId); return; }

            try
            {
                DataProps.PropsData props = DataProps.PropsData.NewProps(skillId, 1);
                u.data.unitData.StudyActionMartialPropTip(props, true);
                Tip("已学会：" + SkillName(skillId));
            }
            catch (Exception e)
            {
                MelonLogger.Error("学习武技失败: " + e.Message);
                Tip("学习失败，可改用「给秘籍」");
            }
        }

        /// <summary>
        /// 按 ID 直接发一本秘籍到背包，走正常的道具发放流程。
        /// </summary>
        private static void GiveMartialBook(int skillId)
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) { Tip("还没有进入存档"); return; }
            if (skillId <= 0) { Tip("武技 ID 无效"); return; }

            ConfItemSkillItem conf = g.conf.itemSkill.GetItem(skillId);
            if (conf == null) { Tip("没有这个武技 ID：" + skillId); return; }

            try
            {
                DataProps.PropsData props = DataProps.PropsData.NewProps(skillId, 1);
                u.data.RewardPropItem(props, 1, true);
                Tip("已发放秘籍：" + SkillName(skillId));
            }
            catch (Exception e)
            {
                MelonLogger.Error("发放秘籍失败: " + e.Message);
                Tip("发放失败");
            }
        }

        private static string SkillName(int skillId)
        {
            try
            {
                ConfItemPropsItem ip = g.conf.itemProps.GetItem(skillId);
                if (ip != null) return GameTool.LS(ip.name);
            }
            catch (Exception) { }
            return skillId.ToString();
        }

        // ---------------- 武技列表（主线程构建一次）----------------

        private static void TryBuildSkills()
        {
            if (_skillsJson != null) return;
            if (!_enabled && _skillsTry > 120) return;

            try
            {
                if (g.conf == null || g.conf.itemSkill == null) return;

                var list = g.conf.itemSkill._allConfList;
                if (list == null || list.Count == 0) return;

                StringBuilder sb = new StringBuilder(64 * 1024);
                sb.Append('[');
                bool first = true;

                for (int i = 0; i < list.Count; i++)
                {
                    ConfItemSkillItem s = list[i];
                    if (s == null) continue;

                    string nm = SkillName(s.id);
                    if (string.IsNullOrEmpty(nm)) continue;

                    if (!first) sb.Append(',');
                    first = false;
                    sb.AppendFormat("{{\"id\":{0},\"t\":{1},\"g\":{2},\"l\":{3},\"n\":\"{4}\"}}",
                        s.id, s.skillType, s.grade, s.level, JsonEscape(nm));
                }

                sb.Append(']');
                _skillsJson = sb.ToString();
                MelonLogger.Msg("武技列表已缓存，共 " + list.Count + " 条");
            }
            catch (Exception e)
            {
                _skillsTry++;
                if (_skillsTry == 1) MelonLogger.Warning("构建武技列表失败（会重试）: " + e.Message);
            }
        }

        // ---------------- 道具 / 材料 ----------------

        private static void GiveItem(int itemId, int count)
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) { Tip("还没有进入存档"); return; }
            if (itemId <= 0) { Tip("道具 ID 无效"); return; }
            if (count <= 0) count = 1;
            if (count > 9999) count = 9999;

            ConfItemPropsItem conf = g.conf.itemProps.GetItem(itemId);
            if (conf == null) { Tip("没有这个道具 ID：" + itemId); return; }

            try
            {
                u.data.RewardPropItem(itemId, count, true);
                Tip("已添加：" + GameTool.LS(conf.name) + " ×" + count);
            }
            catch (Exception e)
            {
                MelonLogger.Error("添加道具失败: " + e.Message);
                Tip("添加失败");
            }
        }

        /// <summary>
        /// 构建全量道具表。道具数量很大（数千条），所以只在网页第一次请求时构建一次。
        /// </summary>
        private static void TryBuildItems()
        {
            try
            {
                if (g.conf == null || g.conf.itemProps == null || g.conf.itemType == null) return;

                var list = g.conf.itemProps._allConfList;
                if (list == null || list.Count == 0) return;

                EnsureTypeCache();

                StringBuilder sb = new StringBuilder(512 * 1024);
                sb.Append('[');
                bool first = true;
                int built = 0;

                for (int i = 0; i < list.Count; i++)
                {
                    ConfItemPropsItem ip = list[i];
                    if (ip == null || ip.id <= 0) continue;

                    string nm;
                    try { nm = GameTool.LS(ip.name); }
                    catch (Exception) { nm = ip.name; }
                    if (string.IsNullOrEmpty(nm)) continue;

                    string tn = Lookup(_typeNameCache, ip.type);
                    string tg = Lookup(_typeGroupCache, ip.type);

                    if (!first) sb.Append(',');
                    first = false;
                    built++;

                    sb.AppendFormat("{{\"id\":{0},\"n\":\"{1}\",\"t\":{2},\"tn\":\"{3}\",\"tg\":\"{4}\",\"l\":{5}}}",
                        ip.id, JsonEscape(nm), ip.type, JsonEscape(tn), JsonEscape(tg), ip.level);
                }

                sb.Append(']');
                _itemsJson = sb.ToString();

                StringBuilder ts = new StringBuilder();
                ts.Append('[');
                bool f2 = true;
                foreach (KeyValuePair<int, string> kv in _typeNameCache)
                {
                    if (!f2) ts.Append(',');
                    f2 = false;
                    ts.AppendFormat("{{\"t\":{0},\"n\":\"{1}\",\"g\":\"{2}\"}}",
                        kv.Key, JsonEscape(kv.Value), JsonEscape(Lookup(_typeGroupCache, kv.Key)));
                }
                ts.Append(']');
                _itemTypesJson = ts.ToString();

                MelonLogger.Msg("道具表已缓存，共 " + built + " 条");
            }
            catch (Exception e)
            {
                MelonLogger.Warning("构建道具表失败（会重试）: " + e.Message);
            }
        }

        private static void EnsureTypeCache()
        {
            if (_typeNameCache != null) return;

            _typeNameCache = new Dictionary<int, string>();
            _typeGroupCache = new Dictionary<int, string>();

            var types = g.conf.itemType._allConfList;
            if (types == null) return;

            for (int i = 0; i < types.Count; i++)
            {
                ConfItemTypeItem it = types[i];
                if (it == null) continue;
                if (_typeNameCache.ContainsKey(it.id)) continue;

                string nm, grp;
                try { nm = GameTool.LS(it.name); }
                catch (Exception) { nm = it.name; }
                try { grp = GameTool.LS(it.uiLabel); }
                catch (Exception) { grp = it.uiLabel; }

                _typeNameCache[it.id] = string.IsNullOrEmpty(nm) ? ("类型" + it.id) : nm;

                // 很多条目的 uiLabel 是 "0"，直接用会变成名为 "0" 的筛选按钮，退回小类名
                if (string.IsNullOrEmpty(grp) || grp == "0") grp = _typeNameCache[it.id];
                _typeGroupCache[it.id] = grp;
            }
        }

        private static string Lookup(Dictionary<int, string> map, int key)
        {
            if (map == null) return "";
            string v;
            if (map.TryGetValue(key, out v)) return v;
            return "";
        }

        // ---------------- 伴侣 / 道侣 ----------------

        private static void RebuildPartners()
        {
            List<string> parts = new List<string>();

            try
            {
                WorldUnitBase p = GetPlayer();
                if (p != null)
                {
                    DataUnit.RelationData rel = p.data.unitData.relationData;
                    HashSet<string> seen = new HashSet<string>();

                    CollectPartner(p, rel, rel.married, "配偶", parts, seen);

                    var lover = rel.lover;
                    if (lover != null)
                    {
                        for (int i = 0; i < lover.Count; i++)
                            CollectPartner(p, rel, lover[i], "道侣", parts, seen);
                    }
                }
            }
            catch (Exception e)
            {
                MelonLogger.Warning("构建伴侣列表失败: " + e.Message);
            }

            _partnersJson = "[" + string.Join(",", parts.ToArray()) + "]";
        }

        private static void CollectPartner(WorldUnitBase p, DataUnit.RelationData rel, string id, string kind,
                                           List<string> parts, HashSet<string> seen)
        {
            if (string.IsNullOrEmpty(id) || id == "0") return;
            if (!seen.Add(id)) return;

            WorldUnitBase u = null;
            try { u = g.world.unit.GetUnit(id); }
            catch (Exception) { }
            if (u == null) return;

            string nm = "";
            int grade = 0, intim = 0, exp = 0;

            try
            {
                nm = u.data.unitData.propertyData.GetName();
                grade = u.data.dynUnitData.GetGrade();
                exp = u.data.dynUnitData.exp.value;
                intim = rel.GetIntim(id);
            }
            catch (Exception) { }

            parts.Add(string.Format(
                "{{\"id\":\"{0}\",\"n\":\"{1}\",\"k\":\"{2}\",\"g\":{3},\"intim\":{4},\"exp\":{5}}}",
                JsonEscape(id), JsonEscape(nm), kind, grade, intim, exp));
        }

        /// <summary>直接把好感设成指定值</summary>
        private static void SetPartnerIntim(string unitId, int value)
        {
            WorldUnitBase p = GetPlayer();
            if (p == null) { Tip("还没有进入存档"); return; }
            if (string.IsNullOrEmpty(unitId)) { Tip("缺少对象"); return; }

            try
            {
                p.data.unitData.relationData.SetIntim(unitId, value);
                Tip("好感已设为 " + value);
                _wantPartners = true;
            }
            catch (Exception e)
            {
                MelonLogger.Error("设置好感失败: " + e.Message);
                Tip("设置失败");
            }
        }

        /// <summary>给指定单位加修为</summary>
        private static void AddPartnerExp(string unitId, int value)
        {
            WorldUnitBase u = null;
            try { u = g.world.unit.GetUnit(unitId); }
            catch (Exception) { }

            if (u == null) { Tip("找不到该对象"); return; }
            if (value <= 0) value = 1000;

            try
            {
                u.data.unitData.propertyData.AddExp(value);
                Tip("对方修为 +" + value);
                _wantPartners = true;
            }
            catch (Exception e)
            {
                MelonLogger.Error("增加修为失败: " + e.Message);
                Tip("增加失败");
            }
        }

        // ---------------- NPC 名册 / 强行结为道侣 ----------------

        /// <summary>
        /// 把全地图 NPC 的名字+境界+对玩家好感做成一份缓存，供网页搜索。
        /// 只在第一次打开该面板时构建一次。
        /// </summary>
        private static void TryBuildNpcs()
        {
            try
            {
                if (g.world == null || g.world.unit == null) return;

                WorldUnitBase p = GetPlayer();
                if (p == null) return;

                var list = g.world.unit.GetUnits(false);
                if (list == null || list.Count == 0) return;

                DataUnit.RelationData rel = p.data.unitData.relationData;
                string selfId = p.data.unitData.unitID;

                StringBuilder sb = new StringBuilder(256 * 1024);
                sb.Append('[');
                bool first = true;
                int n = 0;

                for (int i = 0; i < list.Count; i++)
                {
                    WorldUnitBase u = list[i];
                    if (u == null) continue;

                    string id;
                    string nm;
                    int grade, intim = 0;

                    try
                    {
                        id = u.data.unitData.unitID;
                        nm = u.data.unitData.propertyData.GetName();
                        grade = u.data.dynUnitData.GetGrade();
                    }
                    catch (Exception) { continue; }

                    if (string.IsNullOrEmpty(id) || id == selfId || string.IsNullOrEmpty(nm)) continue;

                    try { intim = rel.GetIntim(id); }
                    catch (Exception) { }

                    if (!first) sb.Append(',');
                    first = false;
                    n++;

                    sb.AppendFormat("{{\"id\":\"{0}\",\"n\":\"{1}\",\"g\":{2},\"intim\":{3}}}",
                        JsonEscape(id), JsonEscape(nm), grade, intim);
                }

                sb.Append(']');
                _npcsJson = sb.ToString();
                MelonLogger.Msg("NPC 名册已缓存，共 " + n + " 人");
            }
            catch (Exception e)
            {
                MelonLogger.Warning("构建 NPC 名册失败（会重试）: " + e.Message);
            }
        }

        /// <summary>
        /// 结为道侣。调用游戏自己的 UnitActionRoleMarry，让游戏处理双向关系、
        /// 好感、日志和成就，避免直接往 lover 数组里塞导致数据不一致。
        /// </summary>
        private static void MarryUnit(string unitId, string mode)
        {
            WorldUnitBase p = GetPlayer();
            if (p == null) { Tip("还没有进入存档"); return; }
            if (string.IsNullOrEmpty(unitId)) { Tip("缺少对象"); return; }

            WorldUnitBase u = null;
            try { u = g.world.unit.GetUnit(unitId); }
            catch (Exception) { }

            if (u == null) { Tip("找不到该对象"); return; }
            if (u.data.unitData.unitID == p.data.unitData.unitID) { Tip("不能对自己使用"); return; }

            string nm = "对方";
            try { nm = u.data.unitData.propertyData.GetName(); }
            catch (Exception) { }

            try
            {
                if (mode == "direct")
                {
                    MarryDirect(p, u);
                    Tip("已强制写入与 " + nm + " 的道侣关系");
                }
                else
                {
                    bool complete = mode != "0";
                    UnitActionRoleMarry act = new UnitActionRoleMarry(u, complete, p.data.unitData.GetPoint());
                    int r = p.CreateAction(act, true);

                    // 返回 0 只代表动作创建成功，不代表关系已经建立。
                    // 真正的结果要看游戏内的关系面板，不能在这里宣称成功。
                    Tip(r == 0
                        ? ("已发起与 " + nm + " 结为道侣，请在游戏内关系面板确认")
                        : ("结为道侣被拒绝（返回 " + r + "）"));
                }

                _wantPartners = true;
                _npcsJson = null;
                _wantNpcs = false;
            }
            catch (Exception e)
            {
                MelonLogger.Error("结为道侣异常: " + e.Message);
                Tip("结为道侣异常，详见日志");
            }
        }

        /// <summary>
        /// 直接写双向道侣关系。绕开游戏流程，属于「强行」模式：
        /// 两侧 lover 列表 + 双方好感 + 关系缓存刷新，缺一不可。
        /// </summary>
        private static void MarryDirect(WorldUnitBase p, WorldUnitBase u)
        {
            string pid = p.data.unitData.unitID;
            string uid = u.data.unitData.unitID;

            DataUnit.RelationData pr = p.data.unitData.relationData;
            DataUnit.RelationData ur = u.data.unitData.relationData;

            if (!LoverContains(pr.lover, uid)) pr.lover.Add(uid);
            if (!LoverContains(ur.lover, pid)) ur.lover.Add(pid);

            if (pr.GetIntim(uid) < 100) pr.SetIntim(uid, 100);
            if (ur.GetIntim(pid) < 100) ur.SetIntim(pid, 100);

            try { p.data.UpdateAllUnitRelation(); } catch (Exception) { }
            try { u.data.UpdateAllUnitRelation(); } catch (Exception) { }

            MelonLogger.Msg("强行写入道侣: " + pid + " <-> " + uid);
        }

        private static bool LoverContains(Il2CppSystem.Collections.Generic.List<string> list, string id)
        {
            if (list == null) return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] == id) return true;
            }
            return false;
        }

        // ---------------- 宗门 ----------------

        private static MapBuildSchool GetSchool()
        {
            try
            {
                WorldUnitBase p = GetPlayer();
                if (p == null) return null;
                return p.data.school;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void RebuildSchool()
        {
            try
            {
                MapBuildSchool s = GetSchool();
                if (s == null) { _schoolJson = "{\"inSchool\":false}"; return; }

                DataBuildSchool.SchoolData b = s.buildData;
                if (b == null) { _schoolJson = "{\"inSchool\":false}"; return; }

                DataBuildSchool.PropertyData pd = b.propertyData;

                string name = "";
                try { name = GameTool.LS(s.name); }
                catch (Exception) { name = s.name; }
                if (string.IsNullOrEmpty(name)) name = "无名宗门";

                _schoolJson = string.Format(
                    "{{\"inSchool\":true,\"name\":\"{0}\",\"level\":{1}," +
                    "\"money\":{2},\"reputation\":{3},\"faith\":{4},\"member\":{5}," +
                    "\"prosperous\":{6},\"prosperousMax\":{7},\"loyal\":{8}," +
                    "\"medicina\":{9},\"mine\":{10},\"hp\":{11},\"hpMax\":{12}}}",
                    JsonEscape(name), pd == null ? 0 : pd.level,
                    b.money, b.reputation, b.faithMoney, b.totalMember,
                    pd == null ? 0 : pd.prosperous, pd == null ? 0 : pd.prosperousMax,
                    pd == null ? 0 : pd.loyal,
                    pd == null ? 0 : pd.medicina, pd == null ? 0 : pd.mine,
                    pd == null ? 0 : pd.largeArrayHP, pd == null ? 0 : pd.largeArrayHPMax);
            }
            catch (Exception e)
            {
                MelonLogger.Warning("读取宗门失败: " + e.Message);
                _schoolJson = "{\"inSchool\":false,\"err\":\"" + JsonEscape(e.Message) + "\"}";
            }
        }

        /// <summary>宗门操作：field = money / rep / faith / prosper / loyal / herb / mine / hp</summary>
        private static void SchoolAction(string field, int value)
        {
            MapBuildSchool s = GetSchool();
            if (s == null) { Tip("你还没有加入宗门"); return; }

            DataBuildSchool.SchoolData b = s.buildData;
            if (b == null) { Tip("读取宗门数据失败"); return; }

            DataBuildSchool.PropertyData pd = b.propertyData;

            try
            {
                switch (field)
                {
                    case "money":
                        b.AddMoney(value > 0 ? value : 100000);
                        Tip("宗门灵石 +" + (value > 0 ? value : 100000));
                        break;

                    case "rep":
                        b.AddReputation(value > 0 ? value : 1000);
                        Tip("宗门声望 +" + (value > 0 ? value : 1000));
                        break;

                    case "faith":
                        b.AddFaithMoney(value > 0 ? value : 100000);
                        Tip("宗门信仰 +" + (value > 0 ? value : 100000));
                        break;

                    case "prosper":
                        if (pd == null) { Tip("无宗门属性数据"); return; }
                        pd.prosperous = pd.prosperousMax;
                        Tip("繁荣已拉满");
                        break;

                    case "loyal":
                        if (pd == null) { Tip("无宗门属性数据"); return; }
                        pd.AddLoyal(value > 0 ? value : 100);
                        Tip("宗门忠诚 +" + (value > 0 ? value : 100));
                        break;

                    case "herb":
                        if (pd == null) { Tip("无宗门属性数据"); return; }
                        pd.AddMedicina(value > 0 ? value : 1000);
                        Tip("药材 +" + (value > 0 ? value : 1000));
                        break;

                    case "mine":
                        if (pd == null) { Tip("无宗门属性数据"); return; }
                        pd.AddMine(value > 0 ? value : 1000);
                        Tip("矿材 +" + (value > 0 ? value : 1000));
                        break;

                    case "hp":
                        if (pd == null) { Tip("无宗门属性数据"); return; }
                        pd.largeArrayHP = pd.largeArrayHPMax;
                        Tip("宗门大阵已修复");
                        break;

                    default:
                        Tip("未知宗门操作: " + field);
                        return;
                }

                _wantSchool = true;
            }
            catch (Exception e)
            {
                MelonLogger.Error("宗门操作失败: " + e.Message);
                Tip("宗门操作失败，详见日志");
            }
        }

        // ---------------- 气运 ----------------

        private static void RebuildLucks()
        {
            List<string> parts = new List<string>();

            try
            {
                WorldUnitBase p = GetPlayer();
                var list = p == null ? null : p.allLuck;

                if (list != null)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        WorldUnitLuckBase l = list[i];
                        if (l == null) continue;

                        string nm = "";
                        string tips = "";
                        int id = 0, type = 0, level = 0;

                        try
                        {
                            ConfRoleCreateFeatureItem conf = l.luckConf;
                            if (conf != null)
                            {
                                id = conf.id;
                                nm = GameTool.LS(conf.name);
                                tips = GameTool.LS(conf.tips);
                                type = conf.type;
                                level = conf.level;
                            }
                        }
                        catch (Exception) { }

                        if (string.IsNullOrEmpty(nm)) nm = "气运" + id;

                        parts.Add(string.Format("{{\"id\":{0},\"n\":\"{1}\",\"t\":{2},\"l\":{3},\"d\":\"{4}\"}}",
                            id, JsonEscape(nm), type, level, JsonEscape(tips)));
                    }
                }
            }
            catch (Exception e)
            {
                MelonLogger.Warning("读取气运失败: " + e.Message);
            }

            _lucksJson = "[" + string.Join(",", parts.ToArray()) + "]";
        }

        /// <summary>全量气运池，供网页搜索。1248 条，首次请求时构建一次。</summary>
        private static void TryBuildLuckPool()
        {
            try
            {
                if (g.conf == null || g.conf.roleCreateFeature == null) return;

                var list = g.conf.roleCreateFeature._allConfList;
                if (list == null || list.Count == 0) return;

                StringBuilder sb = new StringBuilder(256 * 1024);
                sb.Append('[');
                bool first = true;
                int n = 0;

                for (int i = 0; i < list.Count; i++)
                {
                    ConfRoleCreateFeatureItem c = list[i];
                    if (c == null || c.id <= 0) continue;

                    string nm, tips;
                    try { nm = GameTool.LS(c.name); }
                    catch (Exception) { nm = c.name; }
                    if (string.IsNullOrEmpty(nm)) continue;
                    try { tips = GameTool.LS(c.tips); }
                    catch (Exception) { tips = c.tips; }

                    if (!first) sb.Append(',');
                    first = false;
                    n++;

                    sb.AppendFormat("{{\"id\":{0},\"n\":\"{1}\",\"t\":{2},\"l\":{3},\"d\":\"{4}\"}}",
                        c.id, JsonEscape(nm), c.type, c.level, JsonEscape(tips));
                }

                sb.Append(']');
                _luckPoolJson = sb.ToString();
                MelonLogger.Msg("气运池已缓存，共 " + n + " 条");
            }
            catch (Exception e)
            {
                MelonLogger.Warning("构建气运池失败（会重试）: " + e.Message);
            }
        }

        private static void LuckAdd(int id)
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) { Tip("还没有进入存档"); return; }
            if (id <= 0) { Tip("气运 ID 无效"); return; }

            try
            {
                ConfRoleCreateFeatureItem conf = g.conf.roleCreateFeature.GetItem(id);
                if (conf == null) { Tip("没有这个气运 ID: " + id); return; }

                int r = u.CreateAction(new UnitActionLuckAdd(id), true);
                Tip(r == 0 ? ("已添加气运：" + GameTool.LS(conf.name)) : ("添加被拒绝（返回 " + r + "）"));
                _wantLucks = true;
            }
            catch (Exception e)
            {
                MelonLogger.Error("添加气运失败: " + e.Message);
                Tip("添加气运失败，详见日志");
            }
        }

        private static void LuckDel(int id)
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) { Tip("还没有进入存档"); return; }
            if (id <= 0) { Tip("气运 ID 无效"); return; }

            try
            {
                int r = u.CreateAction(new UnitActionLuckDel(id), true);
                Tip(r == 0 ? "已移除该气运" : ("移除被拒绝（返回 " + r + "）"));
                _wantLucks = true;
            }
            catch (Exception e)
            {
                MelonLogger.Error("移除气运失败: " + e.Message);
                Tip("移除气运失败，详见日志");
            }
        }

        /// <summary>
        /// 自定义气运：复制一个现有气运的配置（继承其 effect 效果串），换 id 和新名字后注册进运行时配置表，再正常添加。
        /// 效果必须复用已有 RoleEffect，所以"自定义"的是名字与外观，数值效果来自模板。
        /// </summary>
        private static void LuckCustom(string baseIdStr, string newName)
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) { Tip("还没有进入存档"); return; }

            int baseId = ParseInt(baseIdStr, 0);
            if (baseId <= 0) { Tip("模板气运 ID 无效"); return; }
            if (string.IsNullOrEmpty(newName)) { Tip("名字不能为空"); return; }
            if (newName.Length > 24) newName = newName.Substring(0, 24);

            ConfRoleCreateFeatureItem baseConf = g.conf.roleCreateFeature.GetItem(baseId);
            if (baseConf == null) { Tip("找不到模板气运: " + baseId); return; }

            try
            {
                int newId = NextCustomLuckId();

                ConfRoleCreateFeatureItem item = new ConfRoleCreateFeatureItem(
                    newId,
                    baseConf.type,
                    baseConf.group,
                    baseConf.level,
                    baseConf.duration,
                    baseConf.refreshType,
                    baseConf.conceal,
                    newName,                 // 直接写中文，LS 找不到会回退原串
                    baseConf.effect,         // 继承效果
                    newName,                 // tips
                    baseConf.iconAndDesc,
                    baseConf.lockLuck,
                    baseConf.introduceText,
                    baseConf.weight,
                    baseConf.globalMax);

                g.conf.roleCreateFeature.AddItem(item);

                int r = u.CreateAction(new UnitActionLuckAdd(newId), true);
                Tip(r == 0 ? ("已创建并添加气运：" + newName) : ("创建成功但添加被拒绝（返回 " + r + "）"));

                _luckPoolJson = null;
                _wantLuckPool = false;
                _wantLucks = true;
            }
            catch (Exception e)
            {
                MelonLogger.Error("自定义气运失败: " + e.Message);
                Tip("自定义气运失败，详见日志");
            }
        }

        private static int _customLuckSeq;

        /// <summary>分配一个不与现有配置冲突的自定义气运 id</summary>
        private static int NextCustomLuckId()
        {
            if (_customLuckSeq == 0) _customLuckSeq = 900000000;
            while (g.conf.roleCreateFeature.GetItem(_customLuckSeq) != null && _customLuckSeq < 999999999)
            {
                _customLuckSeq++;
                }
            return _customLuckSeq++;
        }

        // ---------------- 地图：解锁 / 传送 ----------------

        private static float _lastClickTime;
        private static bool _mapDblClick = true;

        // 地图 UI 每次更新格子信息时，由 Harmony 补丁写入，供双击传送使用
        private static Vector2Int _hoverPoint;
        private static float _hoverTime = -999f;

        internal static void OnGridInfoPoint(Vector2Int p)
        {
            OnMapPoint("legacy", p);
        }

        private static float _lastProbeLog = -999f;

        /// <summary>
        /// 判断当前是否禁止"双击传送"。
        /// 返回 null 表示允许；否则返回被拦截的原因（写进日志用）。
        /// </summary>
        private static string MapTeleportBlockedBy()
        {
            // 地图场景 / 管理器不可用
            MapWorldMgr mw = null;
            try { mw = SceneType.map.world; }
            catch (Exception) { return "no-map-scene"; }
            if (mw == null) return "no-map-mgr";

            // 管理器判定当前不能移动（开 UI、过场、移动中等）
            try
            {
                if (!mw.IsCanMove()) return "cannot-move";
            }
            catch (Exception) { }

            // 鼠标压在 UI 上（背包、菜单、按钮、提示框）
            try
            {
                UnityEngine.EventSystems.EventSystem es = UnityEngine.EventSystems.EventSystem.current;
                if (es != null && es.IsPointerOverGameObject()) return "over-ui";
            }
            catch (Exception) { }

            return null;
        }

        /// <summary>地图各回调统一入口：记录坐标 + 限流打日志</summary>
        internal static void OnMapPoint(string src, Vector2Int p)
        {
            _hoverPoint = p;
            _hoverTime = Time.unscaledTime;

            if (Time.unscaledTime - _lastProbeLog > 0.2f)
            {
                _lastProbeLog = Time.unscaledTime;
                MelonLogger.Msg("地图坐标回调 " + src + " -> (" + p.x + "," + p.y + ")");
            }
        }

        /// <summary>
        /// 地图界面双击左键传送。
        /// 坐标优先取 Harmony 补丁记录的「地图 UI 最近一次更新的格子」，取不到再退回 UIMapMainGridInfo.point。
        /// </summary>
        private static void HandleMapDoubleClick()
        {
            if (!_mapDblClick) return;
            if (!Input.GetMouseButtonDown(0)) return;

            float now = Time.unscaledTime;
            bool dbl = (now - _lastClickTime) < 0.35f;
            _lastClickTime = now;
            if (!dbl) return;

            // 闸门：只有"在大地图上、且没被 UI 挡住"才允许传送，
            // 否则在背包里双击丢道具也会触发传送。
            string block = MapTeleportBlockedBy();
            if (block != null)
            {
                if (Time.unscaledTime - _lastProbeLog > 0.5f)
                {
                    _lastProbeLog = Time.unscaledTime;
                    MelonLogger.Msg("双击忽略: " + block);
                }
                return;
            }

            int x = 0, y = 0;
            string diag = "";

            MapWorldMgr mw = null;
            CameraCtrl cc = null;
            try { SceneMap sm = SceneType.map; mw = sm.world; cc = sm.cameraCtrl; }
            catch (Exception e) { diag += " scene-ex:" + e.GetType().Name; }

            // 候选 1：地图当前选中格
            if (mw != null)
            {
                Vector2Int p1 = mw.curSelectPoint;
                diag += " cur=(" + p1.x + "," + p1.y + ")";
                if (p1.x > 0 && p1.y > 0) { x = p1.x; y = p1.y; }
            }

            // 候选 2：管理器记录的鼠标世界坐标
            if (x <= 0 && mw != null)
            {
                Vector2 lm = mw.lastMousePosi;
                if (lm.x != 0f || lm.y != 0f)
                {
                    Vector2Int p2 = mw.WorldToPoint(lm);
                    diag += " lm=(" + p2.x + "," + p2.y + ")";
                    if (p2.x > 0 && p2.y > 0) { x = p2.x; y = p2.y; }
                }
                else diag += " lm=0";
            }

            // 候选 3：地图相机（SceneMap.cameraCtrl.ca）
            if (x <= 0 && mw != null && cc != null && cc.ca != null)
            {
                try
                {
                    Camera cam = cc.ca;
                    Vector3 sp = new Vector3(Input.mousePosition.x, Input.mousePosition.y, -cam.transform.position.z);
                    Vector3 wp = cam.ScreenToWorldPoint(sp);
                    Vector2Int p3 = mw.WorldToPoint(new Vector2(wp.x, wp.y));
                    diag += " camctrl=(" + p3.x + "," + p3.y + ")";
                    if (p3.x > 0 && p3.y > 0) { x = p3.x; y = p3.y; }
                }
                catch (Exception e) { diag += " camctrl-ex:" + e.GetType().Name; }
            }

            // 候选 4：主相机
            if (x <= 0 && mw != null)
            {
                try
                {
                    Camera cam = Camera.main;
                    if (cam != null)
                    {
                        Vector3 sp = new Vector3(Input.mousePosition.x, Input.mousePosition.y, -cam.transform.position.z);
                        Vector3 wp = cam.ScreenToWorldPoint(sp);
                        Vector2Int p4 = mw.WorldToPoint(new Vector2(wp.x, wp.y));
                        diag += " main=(" + p4.x + "," + p4.y + ")";
                        if (p4.x > 0 && p4.y > 0) { x = p4.x; y = p4.y; }
                    }
                    else diag += " main=null";
                }
                catch (Exception e) { diag += " main-ex:" + e.GetType().Name; }
            }

            MelonLogger.Msg("双击候选:" + diag + " 选中=(" + x + "," + y + ")");

            if (x <= 0 || y <= 0) return;
            Teleport(x, y);
        }

        /// <summary>
        /// 解锁全图。逐格写入 openGridPoints（已探索）与 viewGridPoints（可见）。
        /// 每格一次 interop 调用，200×200 的量级会有一次明显卡顿，属预期。
        /// </summary>
        private static void UnlockMap()
        {
            try
            {
                if (g.data == null || g.data.dataGrid == null || g.data.dataMap == null)
                {
                    Tip("地图还没加载");
                    return;
                }

                DataGrid.Grid grid = g.data.dataGrid.data;
                DataMap.Map map = g.data.dataMap.data;
                if (grid == null || map == null) { Tip("地图数据为空"); return; }

                int w = grid.mapWidth;
                int h = grid.mapHeight;
                if (w <= 0 || h <= 0) { Tip("地图尺寸异常: " + w + "x" + h); return; }

                int opened = 0;
                int viewed = 0;

                for (int x = 0; x < w; x++)
                {
                    for (int y = 0; y < h; y++)
                    {
                        Vector2Int p = new Vector2Int(x, y);
                        try
                        {
                            if (!map.IsOpenGrid(p)) { map.AddOpenGrid(p); opened++; }
                            map.AddViewGrid(p);
                            viewed++;
                        }
                        catch (Exception) { }
                    }
                }

                Tip("全图解锁完成：新开 " + opened + " 格，可见 " + viewed + " 格（" + w + "×" + h + "）");
                MelonLogger.Msg("全图解锁: 新开=" + opened + " 可见=" + viewed + " 尺寸=" + w + "x" + h);
            }
            catch (Exception e)
            {
                MelonLogger.Error("解锁全图失败: " + e.Message);
                Tip("解锁全图失败，详见日志");
            }
        }

        /// <summary>
        /// 传送到指定坐标。优先走官方的 UnitActionMovePlayer（会处理路径、天数、事件）；
        /// 被判定拒绝时退回直接设置坐标。
        /// </summary>
        private static void Teleport(int x, int y)
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) { Tip("还没有进入存档"); return; }

            if (x <= 0 || y <= 0) { Tip("坐标要大于 0（地图约 1-200）"); return; }

            Vector2Int p = new Vector2Int(x, y);

            try
            {
                UnitActionMovePlayer act = new UnitActionMovePlayer(p);
                int r = u.CreateAction(act, true);

                if (r == 0)
                {
                    Tip("已传送到 (" + x + ", " + y + ")");
                }
                else
                {
                    u.data.unitData.SetPoint(p);
                    try { g.data.dataMap.data.OpenMask(p, 3, true); } catch (Exception) { }
                    Tip("官方移动被拒(返回 " + r + ")，已直接设置坐标 (" + x + ", " + y + ")");
                }

                MelonLogger.Msg("传送 (" + x + "," + y + ") 结果=" + r);
            }
            catch (Exception e)
            {
                MelonLogger.Error("传送失败: " + e.Message);
                Tip("传送失败，详见日志");
            }
        }

        // ---------------- 副本爆率 ----------------

        private static volatile string _dropJson = "[]";
        private static volatile bool _wantDrop;
        private static Dictionary<int, int[]> _dropOrigin;   // id -> [monst, elite, boss]

        private static Il2CppSystem.Collections.Generic.List<ConfRuleDungeonDropItem> DropList()
        {
            try
            {
                if (g.conf == null || g.conf.ruleDungeonDrop == null) return null;
                var l = g.conf.ruleDungeonDrop._allConfList;
                return l;
            }
            catch (Exception) { return null; }
        }

        private static void RebuildDropRates()
        {
            StringBuilder sb = new StringBuilder(16 * 1024);
            sb.Append('[');
            bool first = true;

            try
            {
                var list = DropList();
                if (list != null)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        ConfRuleDungeonDropItem it = list[i];
                        if (it == null) continue;

                        if (!first) sb.Append(',');
                        first = false;
                        sb.AppendFormat("{{\"id\":{0},\"m\":{1},\"e\":{2},\"b\":{3}}}", it.id, it.monstDrop, it.eliteDrop, it.bossDrop);
                    }
                }
            }
            catch (Exception e)
            {
                MelonLogger.Warning("读取爆率失败: " + e.Message);
            }

            sb.Append(']');
            _dropJson = sb.ToString();
        }

        /// <summary>
        /// 把副本爆率拉到当前值的 10 倍（上限 100000）。首次执行会记录原始值，供恢复用。
        /// </summary>
        private static void DropMax()
        {
            try
            {
                var list = DropList();
                if (list == null || list.Count == 0) { Tip("读取不到副本爆率表"); return; }

                if (_dropOrigin == null) _dropOrigin = new Dictionary<int, int[]>();

                int changed = 0;
                int sampleBefore = -1, sampleAfter = -1;

                for (int i = 0; i < list.Count; i++)
                {
                    ConfRuleDungeonDropItem it = list[i];
                    if (it == null) continue;

                    if (!_dropOrigin.ContainsKey(it.id))
                        _dropOrigin[it.id] = new int[] { it.monstDrop, it.eliteDrop, it.bossDrop };

                    if (sampleBefore < 0) sampleBefore = it.bossDrop;

                    it.monstDrop = Scale(it.monstDrop);
                    it.eliteDrop = Scale(it.eliteDrop);
                    it.bossDrop = Scale(it.bossDrop);

                    if (sampleAfter < 0) sampleAfter = it.bossDrop;
                    changed++;
                }

                Tip("副本爆率已拉满：" + changed + " 条");
                MelonLogger.Msg("爆率拉满: " + changed + " 条，bossDrop 示例 " + sampleBefore + " -> " + sampleAfter);
                _wantDrop = true;
            }
            catch (Exception e)
            {
                MelonLogger.Error("爆率拉满失败: " + e.Message);
                Tip("爆率拉满失败，详见日志");
            }
        }

        private static int Scale(int v)
        {
            long n = (long)v * 10L;
            if (n > 100000L) n = 100000L;
            if (n < 1000L) n = 1000L;   // 原本是 0 的也至少给到 1000
            return (int)n;
        }

        private static void DropRestore()
        {
            try
            {
                if (_dropOrigin == null || _dropOrigin.Count == 0) { Tip("没有可恢复的原始值"); return; }
                var list = DropList();
                if (list == null) { Tip("读取不到副本爆率表"); return; }

                int n = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    ConfRuleDungeonDropItem it = list[i];
                    if (it == null) continue;

                    int[] o;
                    if (!_dropOrigin.TryGetValue(it.id, out o)) continue;

                    it.monstDrop = o[0];
                    it.eliteDrop = o[1];
                    it.bossDrop = o[2];
                    n++;
                }
                Tip("已恢复原始爆率：" + n + " 条");
                _wantDrop = true;
            }
            catch (Exception e)
            {
                MelonLogger.Error("恢复爆率失败: " + e.Message);
            }
        }

        /// <summary>
        /// 提升幸运。GameItemReward 里有 noLuckAffect 标记，说明幸运参与掉落判定，
        /// 这是游戏自带机制，比硬改权重安全。
        /// </summary>
        private static void AddLuck(int n)
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) { Tip("还没有进入存档"); return; }
            if (n <= 0) n = 1000;

            try
            {
                WorldUnitDynData d = u.data.dynUnitData;
                DynInt luck = d.luck;

                int before = luck.value;
                int mn = luck.minValue;
                int mx = luck.maxValue;
                int baseBefore = luck.baseValue;

                // 先尝试抬高钳制上限，再写 baseValue
                try { luck.mMaxValue = mx + n; } catch (Exception) { }
                try { luck.UpdateClampValue(); } catch (Exception) { }
                luck.baseValue = baseBefore + n;

                int after = luck.value;

                Tip("幸运 " + before + " → " + after + "（钳制 " + mn + "~" + mx + "）");
                MelonLogger.Msg("幸运: " + before + " -> " + after + " | 钳制=" + mn + "~" + mx + " | base " + baseBefore + " -> " + luck.baseValue);
            }
            catch (Exception e)
            {
                MelonLogger.Error("提升幸运失败: " + e.Message);
            }
        }
        // ---------------- 掉落百分百（实验） ----------------

        internal static volatile bool Reward100;

        /// <summary>取出某个 rewardID 下的全部配置行（忽略权重与条件）</summary>
        internal static Il2CppSystem.Collections.Generic.List<ConfGameItemRewardItem> GetAllRewardItems(int rewardID)
        {
            try
            {
                if (g.conf == null || g.conf.gameItemReward == null) return null;
                var all = g.conf.gameItemReward._allConfList;
                if (all == null) return null;

                // 单个 rewardID 最多 321 条（8015221），全给会卡死，这里封顶 20 条
                const int MAX_ITEMS = 20;

                var result = new Il2CppSystem.Collections.Generic.List<ConfGameItemRewardItem>();
                for (int i = 0; i < all.Count; i++)
                {
                    ConfGameItemRewardItem it = all[i];
                    if (it == null || it.rewardID != rewardID) continue;
                    result.Add(it);
                    if (result.Count >= MAX_ITEMS) break;
                }
                return result;
            }
            catch (Exception) { return null; }
        }

        private static void ToggleReward100(int on)
        {
            Reward100 = on != 0;
            Tip(Reward100 ? "掉落百分百：开（每次掉落取该组全部条目）" : "掉落百分百：关");
            MelonLogger.Msg("掉落百分百 = " + (Reward100 ? "开" : "关"));
        }
        /// <summary>
        /// 设置背包格子数。propGridNum 是 DynInt，默认有钳制上限，先抬上限再写 baseValue。
        /// </summary>
        private static void SetBagSize(int n)
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) { Tip("还没有进入存档"); return; }
            if (n <= 0) n = 999;

            try
            {
                WorldUnitDynData d = u.data.dynUnitData;
                DynInt g = d.propGridNum;

                int before = g.value;
                int baseBefore = g.baseValue;
                int mx = g.maxValue;
                int delta = n - before;

                bool hasGetter = false;
                try { hasGetter = g.onBaseValueGetCall != null; } catch (Exception) { }

                bool key1 = false, key2 = false, key3 = false;
                try { key1 = global::g.conf.roleEffect.ContainsKey("propGridNum"); } catch (Exception) { }
                try { key2 = global::g.conf.roleEffect.ContainsKey("propGrid"); } catch (Exception) { }
                try { key3 = global::g.conf.roleEffect.ContainsKey("bagGridNum"); } catch (Exception) { }

                MelonLogger.Msg("背包诊断: value=" + before + " base=" + baseBefore + " max=" + mx
                    + " getter=" + hasGetter + " key[propGridNum]=" + key1 + " key[propGrid]=" + key2 + " key[bagGridNum]=" + key3);

                // 1) 直接写 baseValue
                if (n > mx)
                {
                    try { g.mMaxValue = n; } catch (Exception) { }
                    try { g.UpdateClampValue(); } catch (Exception) { }
                }
                g.baseValue = baseBefore + delta;

                // 2) 走游戏自己的属性加成接口
                if (g.value == before && key1)
                {
                    try
                    {
                        global::g.conf.roleEffect.AddValueBase(u, "propGridNum", delta, false);
                        MelonLogger.Msg("背包: 已通过 AddValueBase(propGridNum) 加成 " + delta);
                    }
                    catch (Exception e1) { MelonLogger.Warning("AddValueBase 失败: " + e1.Message); }
                }

                // 3) getter 驱动的 DynInt：用最终值偏移
                if (g.value != n)
                {
                    try
                    {
                        g.SetOffestFixVal(n - g.value);
                        MelonLogger.Msg("背包: SetOffestFixVal(" + (n - before) + ")");
                    }
                    catch (Exception e2) { MelonLogger.Warning("SetOffestFixVal 失败: " + e2.Message); }
                }

                Tip("背包格 " + before + " → " + g.value);
                MelonLogger.Msg("背包格: " + before + " -> " + g.value);
            }
            catch (Exception e)
            {
                MelonLogger.Error("设置背包格失败: " + e.Message);
                Tip("设置失败，详见日志");
            }
        }



        // ---------------- 清理背包 ----------------

        /// <summary>
        /// 清理低价值杂物：只删「道具(类6) / 装备(类3)」中单件价值 ≤ 20 且不可叠加的，
        /// 排除灵石等货币(类0)与特殊(类7)。返回删除条数。
        /// </summary>
        private static int CleanBag(int worthLimit)
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) { Tip("还没有进入存档"); return 0; }
            if (worthLimit <= 0) worthLimit = 20;

            int removed = 0;
            try
            {
                var props = u.data.unitData.propData;
                if (props == null) { Tip("读不到背包"); return 0; }

                var all = props.allProps;
                if (all == null) return 0;

                // 倒序遍历，边删边移除
                for (int i = all.Count - 1; i >= 0; i--)
                {
                    var pd = all[i];
                    if (pd == null) continue;

                    ConfItemPropsItem conf = null;
                    try { conf = pd.propsItem; } catch (Exception) { }
                    if (conf == null) continue;

                    int type = conf.type;
                    if (type != 3 && type != 6) continue;      // 只清装备与道具
                    if (conf.worth > worthLimit) continue;     // 只清低价值
                    if (conf.isOverlay != 0) continue;         // 可叠加的留着

                    try
                    {
                        u.data.CostPropItem(pd, false);
                        removed++;
                    }
                    catch (Exception) { }
                }

                Tip("清理完成：移除 " + removed + " 件（价值≤" + worthLimit + "）");
                MelonLogger.Msg("清理背包: 移除 " + removed + " 件，价值上限=" + worthLimit);
            }
            catch (Exception e)
            {
                MelonLogger.Error("清理背包失败: " + e.Message);
                Tip("清理失败，详见日志");
            }
            return removed;
        }
        /// <summary>
        /// 进阶清理。spec 格式：类型列表;价值上限;品阶上限;是否含可叠加;叠加数量上限
        /// 例如 "3,6;20;0;1;5"
        /// 品阶上限为 0 表示不限制。
        /// </summary>
        private static void CleanBagEx(string spec)
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) { Tip("还没有进入存档"); return; }

            string[] p = (spec ?? "").Split(';');

            HashSet<int> types = new HashSet<int>();
            if (p.Length > 0 && !string.IsNullOrEmpty(p[0]))
            {
                string[] ts = p[0].Split(',');
                for (int i = 0; i < ts.Length; i++)
                {
                    int t;
                    if (int.TryParse(ts[i], out t)) types.Add(t);
                }
            }
            if (types.Count == 0) { types.Add(3); types.Add(6); }

            int worthLimit = p.Length > 1 ? ParseInt(p[1], 20) : 20;
            int levelLimit = p.Length > 2 ? ParseInt(p[2], 0) : 0;
            bool allowStack = p.Length > 3 && p[3] == "1";
            int maxStack = p.Length > 4 ? ParseInt(p[4], 5) : 5;

            int removed = 0;
            int skippedStack = 0;

            try
            {
                var props = u.data.unitData.propData;
                if (props == null) { Tip("读不到背包"); return; }

                var all = props.allProps;
                if (all == null) return;

                for (int i = all.Count - 1; i >= 0; i--)
                {
                    var pd = all[i];
                    if (pd == null) continue;

                    ConfItemPropsItem conf = null;
                    try { conf = pd.propsItem; } catch (Exception) { }
                    if (conf == null) continue;

                    if (!types.Contains(conf.type)) continue;
                    if (worthLimit > 0 && conf.worth > worthLimit) continue;
                    if (levelLimit > 0 && conf.level > levelLimit) continue;

                    bool overlay = conf.isOverlay != 0;
                    if (overlay)
                    {
                        if (!allowStack) { skippedStack++; continue; }
                        if (pd.propsCount > maxStack) { skippedStack++; continue; }
                    }

                    try
                    {
                        u.data.CostPropItem(pd, false);
                        removed++;
                    }
                    catch (Exception) { }
                }

                Tip("清理完成：移除 " + removed + " 件，跳过叠加 " + skippedStack + " 件");
                MelonLogger.Msg("清理(进阶): 移除 " + removed + " 件，跳过叠加 " + skippedStack
                    + " | 类型=" + p[0] + " 价值≤" + worthLimit + " 品阶≤" + levelLimit
                    + " 含叠加=" + allowStack + " 叠加上限=" + maxStack);
            }
            catch (Exception e)
            {
                MelonLogger.Error("进阶清理失败: " + e.Message);
                Tip("清理失败，详见日志");
            }
        }
        // ---------------- 自动攻击 ----------------

        private static bool _autoAttack;
        private static float _lastAutoAtk;
        private static float _autoInterval = 0.35f;
        private static GUIStyle _btnStyle;

        private static void ToggleAutoAttack(int on)
        {
            _autoAttack = on != 0;
            Tip(_autoAttack ? "自动攻击：开" : "自动攻击：关");
            MelonLogger.Msg("自动攻击 = " + (_autoAttack ? "开" : "关"));
        }

        private static void TryAutoAttack()
        {
            try
            {
                if (SceneType.battle == null) return;

                var map = SceneType.battle.battleMap;
                if (map == null) return;

                UnitCtrlPlayer ctrl = map.playerUnitCtrl;
                if (ctrl == null) return;

                UnitPlayerInputCtrl ic = ctrl.inputCtrl;
                if (ic == null) return;

                ic.UseSkill(MartialType.SkillLeft);
            }
            catch (Exception) { }
        }

        private static bool _noCd;
        private static float _lastNoCdApply;

        private static void ToggleNoCd(int on)
        {
            _noCd = on != 0;
            Tip(_noCd ? "无CD/无限技能：开" : "无CD/无限技能：关");
            MelonLogger.Msg("无CD = " + (_noCd ? "开" : "关"));
        }

        /// <summary>把玩家所有技能的 cd 与 mpCost 归零</summary>
        private static void ApplyNoCd()
        {
            try
            {
                if (SceneType.battle == null) return;
                var map = SceneType.battle.battleMap;
                if (map == null) return;
                UnitCtrlPlayer ctrl = map.playerUnitCtrl;
                if (ctrl == null) return;

                var skills = ctrl.skills;
                if (skills == null) return;

                for (int i = 0; i < skills.Count; i++)
                {
                    SkillAttack atk = skills[i];
                    if (atk == null) continue;

                    SkillDataAttack d = atk.data;
                    if (d == null) continue;

                    try { if (d.cd.value != 0) d.cd.baseValue = 0; } catch (Exception) { }
                    try { if (d.mpCost.value != 0) d.mpCost.baseValue = 0; } catch (Exception) { }
                }
            }
            catch (Exception) { }
        }

        /// <summary>左下角开关：用 IMGUI 画在游戏画面上</summary>
        public override void OnGUI()
        {
            try
            {
                if (_btnStyle == null)
                {
                    _btnStyle = GUI.skin.button;   // IL2CPP 下没有拷贝构造，直接用皮肤里的按钮样式
                    _btnStyle.fontSize = 15;
                    _btnStyle.alignment = TextAnchor.MiddleCenter;
                }

                float w = 132f, h = 38f;
                Rect r = new Rect(Screen.width - w - 14f, 14f, w, h);   // 右上角

                string label = _autoAttack ? "自动攻击：开" : "自动攻击：关";
                _btnStyle.normal.textColor = _autoAttack ? Color.green : Color.white;

                if (GUI.Button(r, label, _btnStyle))
                {
                    _autoAttack = !_autoAttack;
                    MelonLogger.Msg("自动攻击 = " + (_autoAttack ? "开" : "关"));
                }

                Rect r2 = new Rect(Screen.width - w - 14f, 14f + h + 6f, w, h);
                _btnStyle.normal.textColor = _noCd ? Color.green : Color.white;
                if (GUI.Button(r2, _noCd ? "无CD：开" : "无CD：关", _btnStyle))
                {
                    _noCd = !_noCd;
                    MelonLogger.Msg("无CD = " + (_noCd ? "开" : "关"));
                }
            }
            catch (Exception) { }
        }
        // ---------------- 战后奖励 ----------------

        private static bool _battleLootOn = true;
        private static bool _battleHooked;
        private static Il2CppSystem.Action<ETypeData> _battleCb;
        private static float _lastBattleLoot;
        private static List<int> _lootPool;
        private static readonly System.Random _rng = new System.Random();

        private static void EnsureBattleHook()
        {
            if (_battleHooked) return;
            try
            {
                if (g.events == null) return;
                _battleCb = (Il2CppSystem.Action<ETypeData>)OnBattleEnd;
                g.events.On(EBattleType.BattleEnd, _battleCb);
                _battleHooked = true;
                MelonLogger.Msg("已监听战斗结束事件");
            }
            catch (Exception e)
            {
                MelonLogger.Error("监听战斗结束失败: " + e.Message);
            }
        }

        /// <summary>战斗结束：给灵石 + 若干稀有材料。走 RewardPropMoney / RewardPropItem，完全可控。</summary>
        private static void OnBattleEnd(ETypeData e)
        {
            try
            {
                if (!_battleLootOn) return;
                if (Time.unscaledTime - _lastBattleLoot < 5f) return;   // 防抖，避免一次战斗多次结算
                _lastBattleLoot = Time.unscaledTime;

                WorldUnitBase u = GetPlayer();
                if (u == null) return;

                u.data.RewardPropMoney(50000);

                BuildLootPool();
                int given = 0;
                if (_lootPool != null && _lootPool.Count > 0)
                {
                    int n = CommonTool.Random(2, 5);
                    for (int i = 0; i < n; i++)
                    {
                        int id = _lootPool[_rng.Next(_lootPool.Count)];
                        int count = CommonTool.Random(1, 4);
                        try { u.data.RewardPropItem(id, count, false); given++; }
                        catch (Exception) { }
                    }
                }

                Tip("战斗奖励：灵石 +50000，材料 " + given + " 种");
                MelonLogger.Msg("战后奖励: 灵石+50000, 材料 " + given + " 种");
            }
            catch (Exception ex)
            {
                MelonLogger.Warning("战后奖励失败: " + ex.Message);
            }
        }

        private static void BuildLootPool()
        {
            if (_lootPool != null) return;
            _lootPool = new List<int>();
            try
            {
                if (g.conf == null || g.conf.itemRarityMaterials == null) return;
                var list = g.conf.itemRarityMaterials._allConfList;
                if (list == null) return;

                for (int i = 0; i < list.Count; i++)
                {
                    var it = list[i];
                    if (it != null && it.id > 0) _lootPool.Add(it.id);
                }
                MelonLogger.Msg("战后奖励材料池: " + _lootPool.Count + " 种");
            }
            catch (Exception e)
            {
                MelonLogger.Warning("构建材料池失败: " + e.Message);
            }
        }

        private static void ToggleBattleLoot(int on)
        {
            _battleLootOn = on != 0;
            Tip(_battleLootOn ? "战后奖励：开" : "战后奖励：关");
            MelonLogger.Msg("战后奖励 = " + (_battleLootOn ? "开" : "关"));
        }
        // ---------------- 状态快照（每帧刷新，HTTP 线程只读字符串）----------------

        private static void UpdateStatus()
        {
            // 约 10Hz 刷新一次，避免每帧拼字符串
            if ((++_statusTick % 6) != 0) return;

            WorldUnitBase u = GetPlayer();
            if (u == null)
            {
                _statusJson = "{\"inWorld\":false}";
                return;
            }

            WorldUnitDynData d = u.data.dynUnitData;
            string name = JsonEscape(u.data.unitData.propertyData.GetName());

            int gid = d.gradeID.value;
            if (gid != _matGrade) RebuildMat(gid);

            _statusJson = string.Format(
                "{{\"inWorld\":true,\"name\":\"{0}\",\"grade\":{1}," +
                "\"hp\":{2},\"hpMax\":{3},\"mp\":{4},\"mpMax\":{5}," +
                "\"sp\":{6},\"spMax\":{7},\"dp\":{8},\"dpMax\":{9}," +
                "\"health\":{10},\"healthMax\":{11},\"energy\":{12},\"energyMax\":{13}," +
                "\"mood\":{14},\"moodMax\":{15},\"age\":{16},\"life\":{17}," +
                "\"autoFill\":{18},\"hotkeys\":{19},\"mat\":{20},\"px\":{21},\"py\":{22}}}",
                name, d.GetGrade(),
                d.hp.value, d.hpMax.value, d.mp.value, d.mpMax.value,
                d.sp.value, d.spMax.value, d.dp.value, d.dpMax.value,
                d.health.value, d.healthMax.value, d.energy.value, d.energyMax.value,
                d.mood.value, d.moodMax.value, d.age.value, d.life.value,
                _autoFill ? "true" : "false", _enabled ? "true" : "false", _matJson,
                u.data.unitData.pointX, u.data.unitData.pointY);
        }

        /// <summary>
        /// 从突破配置里取出「下一次突破」需要的材料。
        /// 配置表里需要的道具是用下划线拼成的字符串（itemShowA），可以直接按分隔符拆。
        /// </summary>
        private static void RebuildMat(int gid)
        {
            _matGrade = gid;
            _matIds.Clear();

            StringBuilder sb = new StringBuilder(512);
            sb.Append('[');
            bool first = true;

            try
            {
                ConfRoleGradeItem next = g.conf.roleGrade.GetItem(gid + 1);
                string show = next == null ? null : next.itemShowA;

                if (!string.IsNullOrEmpty(show) && show != "0")
                {
                    string[] parts = show.Split('_');
                    for (int i = 0; i < parts.Length; i++)
                    {
                        int id;
                        if (!int.TryParse(parts[i], out id) || id <= 0) continue;
                        if (_matIds.Contains(id)) continue;

                        _matIds.Add(id);
                        if (!first) sb.Append(',');
                        first = false;
                        sb.AppendFormat("{{\"id\":{0},\"n\":\"{1}\"}}", id, JsonEscape(ItemName(id)));
                    }
                }
            }
            catch (Exception e)
            {
                MelonLogger.Warning("读取突破材料失败: " + e.Message);
            }

            sb.Append(']');
            _matJson = sb.ToString();
        }

        private static string ItemName(int itemId)
        {
            try
            {
                ConfItemPropsItem ip = g.conf.itemProps.GetItem(itemId);
                if (ip != null) return GameTool.LS(ip.name);
            }
            catch (Exception) { }
            return itemId.ToString();
        }

        private static void GiveAllMat()
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) { Tip("还没有进入存档"); return; }
            if (_matIds.Count == 0) { Tip("当前没有需要补齐的突破材料"); return; }

            int n = 0;
            for (int i = 0; i < _matIds.Count; i++)
            {
                try
                {
                    u.data.RewardPropItem(_matIds[i], 1, false);
                    n++;
                }
                catch (Exception) { }
            }
            Tip("已补齐突破材料 " + n + " 种");
        }

        // ---------------- HTTP 服务 ----------------

        private static void StartServer()
        {
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, PORT);
                _listener.Start();
                _serverRunning = true;

                Thread t = new Thread(ServerLoop);
                t.IsBackground = true;
                t.Name = "GGBH_Toolbox_Http";
                t.Start();

                MelonLogger.Msg("网页服务已启动: http://127.0.0.1:" + PORT + "/");
            }
            catch (Exception e)
            {
                MelonLogger.Error("网页服务启动失败（端口 " + PORT + " 可能被占用）: " + e.Message);
            }
        }

        private static void ServerLoop()
        {
            while (_serverRunning)
            {
                TcpClient client = null;
                try
                {
                    client = _listener.AcceptTcpClient();
                }
                catch (Exception)
                {
                    break; // listener 已关闭
                }

                try
                {
                    HandleClient(client);
                }
                catch (Exception e)
                {
                    MelonLogger.Warning("HTTP 处理异常: " + e.Message);
                }
                finally
                {
                    try { client.Close(); } catch (Exception) { }
                }
            }
        }

        private static void HandleClient(TcpClient client)
        {
            client.ReceiveTimeout = 5000;
            NetworkStream ns = client.GetStream();

            string requestLine = ReadLine(ns);
            if (string.IsNullOrEmpty(requestLine)) return;

            // 读完请求头
            string header;
            int guard = 0;
            do
            {
                header = ReadLine(ns);
                if (header == null) break;
            }
            while (header.Length > 0 && guard++ < 100);

            string[] parts = requestLine.Split(' ');
            if (parts.Length < 2) return;

            string path = parts[1];

            if (parts[0] == "OPTIONS")
            {
                WriteResponse(ns, 204, "text/plain; charset=utf-8", new byte[0]);
                return;
            }

            string route, query;
            SplitPath(path, out route, out query);

            if (route == "/api/ping")
            {
                WriteJson(ns, "{\"ok\":true,\"mod\":\"八荒工具箱\",\"ver\":\"" + VERSION + "\"}");
                return;
            }

            if (route == "/api/status")
            {
                WriteJson(ns, _statusJson);
                return;
            }

            if (route == "/api/skills")
            {
                // 武技没有固定名表（ItemSkill 是「类型×境界×层」价格模板，名字由前缀运行时合成），
                // 按 ID 穷举只会得到无意义编号，所以这里直接说明而不是返回垃圾数据。
                WriteJson(ns, "{\"ok\":false,\"ready\":false,\"msg\":\"武技为程序生成，无固定名表\"}");
                return;
            }

            if (route == "/api/droprate")
            {
                _wantDrop = true;
                WriteJson(ns, _dropJson);
                return;
            }

            if (route == "/api/lucks")
            {
                _wantLucks = true;
                WriteJson(ns, _lucksJson);
                return;
            }

            if (route == "/api/luckpool")
            {
                string js = _luckPoolJson;
                if (js == null)
                {
                    _wantLuckPool = true;
                    WriteJson(ns, "{\"ok\":false,\"ready\":false}");
                    return;
                }
                WriteJson(ns, js);
                return;
            }

            if (route == "/api/school")
            {
                _wantSchool = true;
                WriteJson(ns, _schoolJson);
                return;
            }

            if (route == "/api/npcs")
            {
                string js = _npcsJson;
                if (js == null)
                {
                    _wantNpcs = true;
                    WriteJson(ns, "{\"ok\":false,\"ready\":false}");
                    return;
                }
                WriteJson(ns, js);
                return;
            }

            if (route == "/api/partners")
            {
                _wantPartners = true;
                WriteJson(ns, _partnersJson);
                return;
            }

            if (route == "/api/items")
            {
                string js = _itemsJson;
                if (js == null)
                {
                    _wantItems = true;
                    WriteJson(ns, "{\"ok\":false,\"ready\":false}");
                    return;
                }
                WriteJson(ns, js);
                return;
            }

            if (route == "/api/itemtypes")
            {
                string js = _itemTypesJson;
                if (js == null) { _wantItems = true; WriteJson(ns, "[]"); return; }
                WriteJson(ns, js);
                return;
            }

            if (route == "/api/action")
            {
                string name = QueryGet(query, "name");
                string value = QueryGet(query, "value");
                string count = QueryGet(query, "count");

                if (string.IsNullOrEmpty(name))
                {
                    WriteJson(ns, "{\"ok\":false,\"msg\":\"缺少 name\"}");
                    return;
                }

                // 只接受白名单，防止网页被别的站点利用
                if (!IsAllowed(name))
                {
                    WriteJson(ns, "{\"ok\":false,\"msg\":\"不允许的指令\"}");
                    return;
                }

                _cmds.Enqueue(name + "|" + (value == null ? "" : value) + "|" + (count == null ? "" : count));
                WriteJson(ns, "{\"ok\":true}");
                return;
            }

            if (route == "/" || route == "/index.html")
            {
                string html = LoadConsoleHtml();
                if (html == null)
                {
                    WriteResponse(ns, 200, "text/html; charset=utf-8", Utf8(
                        "<meta charset='utf-8'><body style='font-family:sans-serif;padding:24px'>" +
                        "<h3>八荒工具箱服务已连接</h3>" +
                        "<p>没找到 八荒控制台.html。把它放到 Mods 文件夹里，" +
                        "或者直接双击那个文件打开。</p></body>"));
                    return;
                }
                WriteResponse(ns, 200, "text/html; charset=utf-8", Utf8(html));
                return;
            }

            WriteResponse(ns, 404, "text/plain; charset=utf-8", Utf8("not found"));
        }

        private static bool IsAllowed(string name)
        {
            switch (name)
            {
                case "heal":
                case "money":
                case "exp":
                case "basis":
                case "breakthrough":
                case "lifespan":
                case "learn":
                case "book":
                case "item":
                case "upmat":
                case "intim":
                case "npexp":
                case "marry":
                case "school":
                case "luckadd":
                case "luckdel":
                case "luckcustom":
                case "unlockmap":
                case "dropmax":
                case "droprestore":
                case "luckup":
                case "reward100":
                case "battleloot":
                case "bagsize":
                case "cleanbag":
                case "cleanbag2":
                case "autoattack":
                case "nocd":
                case "tp":
                case "autofill":
                case "hotkeys":
                    return true;
                default:
                    return false;
            }
        }

        private static string LoadConsoleHtml()
        {
            string[] names = new string[] { "八荒控制台.html", "GGBH_console.html" };

            List<string> dirs = new List<string>();
            try
            {
                string d = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                if (!string.IsNullOrEmpty(d)) dirs.Add(d);
            }
            catch (Exception) { }

            // 程序集可能是从内存加载的，Location 为空，必须准备后备目录
            try { dirs.Add(Path.Combine(Directory.GetCurrentDirectory(), "Mods")); }
            catch (Exception) { }
            try { dirs.Add(AppDomain.CurrentDomain.BaseDirectory); }
            catch (Exception) { }
            try { dirs.Add(Directory.GetCurrentDirectory()); }
            catch (Exception) { }

            for (int i = 0; i < dirs.Count; i++)
            {
                for (int j = 0; j < names.Length; j++)
                {
                    try
                    {
                        string p = Path.Combine(dirs[i], names[j]);
                        if (File.Exists(p)) return File.ReadAllText(p, Encoding.UTF8);
                    }
                    catch (Exception) { }
                }
            }
            return null;
        }

        // ---------------- 底层小工具 ----------------

        private static void WriteJson(NetworkStream ns, string json)
        {
            WriteResponse(ns, 200, "application/json; charset=utf-8", Utf8(json));
        }

        private static void WriteResponse(NetworkStream ns, int code, string contentType, byte[] body)
        {
            string head = "HTTP/1.1 " + code + " " + (code == 200 ? "OK" : code == 204 ? "No Content" : "Not Found") + "\r\n" +
                          "Content-Type: " + contentType + "\r\n" +
                          "Content-Length: " + body.Length + "\r\n" +
                          "Access-Control-Allow-Origin: *\r\n" +
                          "Access-Control-Allow-Methods: GET, OPTIONS\r\n" +
                          "Access-Control-Allow-Headers: *\r\n" +
                          "Cache-Control: no-store\r\n" +
                          "Connection: close\r\n\r\n";

            byte[] headBytes = Encoding.ASCII.GetBytes(head);
            ns.Write(headBytes, 0, headBytes.Length);
            if (body.Length > 0) ns.Write(body, 0, body.Length);
            ns.Flush();
        }

        private static byte[] Utf8(string s)
        {
            return new UTF8Encoding(false).GetBytes(s);
        }

        private static string ReadLine(NetworkStream ns)
        {
            StringBuilder sb = new StringBuilder();
            int b;
            while ((b = ns.ReadByte()) != -1)
            {
                if (b == 13) continue;
                if (b == 10) break;
                if (sb.Length > 8192) break;
                sb.Append((char)b);
            }
            if (b == -1 && sb.Length == 0) return null;
            return sb.ToString();
        }

        private static void SplitPath(string path, out string route, out string query)
        {
            int q = path.IndexOf('?');
            if (q < 0) { route = path; query = ""; }
            else { route = path.Substring(0, q); query = path.Substring(q + 1); }
        }

        private static string QueryGet(string query, string key)
        {
            if (string.IsNullOrEmpty(query)) return null;
            string[] pairs = query.Split('&');
            for (int i = 0; i < pairs.Length; i++)
            {
                int eq = pairs[i].IndexOf('=');
                if (eq <= 0) continue;
                string k = pairs[i].Substring(0, eq);
                if (k != key) continue;
                return Uri.UnescapeDataString(pairs[i].Substring(eq + 1));
            }
            return null;
        }

        private static void SplitCmd(string cmd, out string name, out string a1, out string a2)
        {
            string[] p = cmd.Split('|');
            name = p.Length > 0 ? p[0] : "";
            a1 = p.Length > 1 ? p[1] : "";
            a2 = p.Length > 2 ? p[2] : "";
        }

        private static int ParseInt(string s, int fallback)
        {
            int v;
            if (string.IsNullOrEmpty(s)) return fallback;
            if (int.TryParse(s, out v)) return v;
            return fallback;
        }

        private static string JsonEscape(string s)
        {
            if (s == null) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ").Replace("\r", " ");
        }

        private static string StatusText()
        {
            WorldUnitBase u = GetPlayer();
            if (u == null) return "还没有进入存档";

            WorldUnitDynData d = u.data.dynUnitData;
            return string.Format("{0}　境界{1}　气血{2}/{3}　灵力{4}/{5}",
                u.data.unitData.propertyData.GetName(), d.GetGrade(),
                d.hp.value, d.hpMax.value, d.mp.value, d.mpMax.value);
        }

        private static WorldUnitBase GetPlayer()
        {
            try
            {
                if (g.world == null) return null;
                WorldUnitBase u = g.world.playerUnit;
                if (u == null || u.isDie) return null;
                return u;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void Tip(string text)
        {
            try { UITipItem.AddTip(text, 3f); }
            catch (Exception) { }
            MelonLogger.Msg(text);
        }
    }
    /// <summary>
    /// 地图坐标探针：地图上所有可能携带"格子坐标"的回调都挂上日志，
    /// 用来确定哪个是关键入口（实测 UpdateGridInfo 从不触发）。
    /// </summary>
    internal static class MapProbe
    {
        internal static void OpenGridInfo(Vector2Int p) { Toolbox.OnMapPoint("OpenGridInfo", p); }
        internal static void OpenGridClickInfo(Vector2Int p) { Toolbox.OnMapPoint("OpenGridClickInfo", p); }
        internal static void UpdateUI(Vector2Int p) { Toolbox.OnMapPoint("GridInfo.UpdateUI", p); }
        internal static void UpdateGridInfo(Vector2Int p) { Toolbox.OnMapPoint("GridInfo.UpdateGridInfo", p); }
        internal static void SetPoint(Vector2Int p) { Toolbox.OnMapPoint("GridInfo.set_point", p); }

        internal static void TryAll(HarmonyLib.Harmony h)
        {
            Bind(h, typeof(UIMapMain), "OpenGridInfo", "MapProbe.OpenGridInfo");
            Bind(h, typeof(UIMapMain), "OpenGridClickInfo", "MapProbe.OpenGridClickInfo");
            Bind(h, typeof(UIMapMainGridInfo), "UpdateUI", "MapProbe.UpdateUI");
            Bind(h, typeof(UIMapMainGridInfo), "UpdateGridInfo", "MapProbe.UpdateGridInfo");

            try
            {
                var setter = AccessTools.PropertySetter(typeof(UIMapMainGridInfo), "point");
                if (setter != null)
                {
                    var setPost = typeof(MapProbe).GetMethod("SetPoint",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    h.Patch(setter, null, new HarmonyMethod(setPost));
                    MelonLogger.Msg("探针已挂: GridInfo.set_point");
                }
            }
            catch (Exception e) { MelonLogger.Warning("探针 set_point 失败: " + e.Message); }
        }

        private static void Bind(HarmonyLib.Harmony h, Type type, string method, string postfixName)
        {
            try
            {
                var mi = AccessTools.Method(type, method, new Type[] { typeof(Vector2Int) });
                if (mi == null) { MelonLogger.Warning("找不到方法: " + type.Name + "." + method); return; }

                var post = typeof(MapProbe).GetMethod(postfixName,
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                h.Patch(mi, null, new HarmonyMethod(post));
                MelonLogger.Msg("探针已挂: " + type.Name + "." + method);
            }
            catch (Exception e)
            {
                MelonLogger.Warning("探针 " + method + " 失败: " + e.Message);
            }
        }
    }

    /// <summary>
    /// 掉落百分百：Postfix 替换 GetItems 的返回值，返回该 rewardID 下的全部条目。
    /// 参数只有 int 和 WorldUnitBase，没有 struct，IL2CPP 下可以正常注入。
    /// </summary>
    [HarmonyPatch(typeof(ConfGameItemReward), "GetItems")]
    internal static class Patch_Reward100
    {
        private static void Postfix(int rewardID, ref Il2CppSystem.Collections.Generic.List<ConfGameItemRewardItem> __result)
        {
            try
            {
                if (!Toolbox.Reward100) return;
                var all = Toolbox.GetAllRewardItems(rewardID);
                if (all != null && all.Count > 0) __result = all;
            }
            catch (Exception) { }
        }
    }
}