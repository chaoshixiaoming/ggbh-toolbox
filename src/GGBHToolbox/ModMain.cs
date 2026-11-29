using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using MelonLoader;
using UnityEngine;

[assembly: MelonInfo(typeof(GGBHToolbox.Toolbox), "八荒工具箱", "2.10.0", "dsh")]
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
        private const string VERSION = "2.10.0";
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

        // ---------------- 生命周期 ----------------

        public override void OnApplicationStart()
        {
            StartServer();
            MelonLogger.Msg("已加载 v" + VERSION + "，网页控制台: http://127.0.0.1:" + PORT + "/");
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
                "\"autoFill\":{18},\"hotkeys\":{19},\"mat\":{20}}}",
                name, d.GetGrade(),
                d.hp.value, d.hpMax.value, d.mp.value, d.mpMax.value,
                d.sp.value, d.spMax.value, d.dp.value, d.dpMax.value,
                d.health.value, d.healthMax.value, d.energy.value, d.energyMax.value,
                d.mood.value, d.moodMax.value, d.age.value, d.life.value,
                _autoFill ? "true" : "false", _enabled ? "true" : "false", _matJson);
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
}
