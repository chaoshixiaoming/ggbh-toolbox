# 八荒工具箱 · 与游戏接口的差距盘点

对照基准：`Assembly-CSharp.dll` 的真实签名（经 Mono.Cecil 导出）+ `GGBH_API.chm` 解包文档 + `Mod\modFQA` 配置表。
标记说明：**✅ 已实现** / **🟡 可做未做** / **🔴 不可行或高风险**

## 一、已经覆盖的

| 功能 | 用到的接口 | 状态 |
|---|---|---|
| 回满状态 | `WorldUnitDynData` 各 `DynInt.baseValue` | ✅ |
| 加灵石 | `WorldUnitData.RewardPropMoney` | ✅ |
| 加修为 | `PropertyData.AddExp` | ✅ |
| 加资质/悟性 | 12 个 `basis*` + `talent` | ✅ |
| 寿元 | `dynUnitData.life` | ✅ |
| 突破瓶颈 | `DramaFunctionTool.OptionsFunction("gradePhaseUp_0")` | ✅ |
| 突破材料 | `ConfRoleGrade.GetItem(id+1).itemShowA` | ✅（取行规则待验） |
| 加道具/武器 | `RewardPropItem` + `ConfItemProps` | ✅ |
| 道侣/配偶好感 | `RelationData.GetIntim / SetIntim` | ✅ |
| 对方修为 | `PropertyData.AddExp` | ✅ |
| 强行结为道侣 | `UnitActionRoleMarry` + `CreateAction` | ✅（未实测） |
| 离线图鉴 | 配置 JSON + LocalText | ✅ |
| 状态快照 / 网页服务 | 自建 TcpListener | ✅ |

## 二、可做但还没做（按价值排序）

### 1. 宗门（价值最高，接口最清楚）
- `MapBuildSchool.schoolData.buildSchoolData` → `PropertyData`：`prosperous`（繁荣）、`loyal`（忠诚）、`medicina`（药材）、`mine`（矿材）、`largeArrayHP`
- `SchoolAttrDyn`：任务奖励/攻防/税收等 19 项修正值
- `MapBuildSchool.AddManor / AddRange / GetAllSchools`
- 可做：宗门资源拉满、一键扩张、查看所属宗门状态

### 2. 气运
- `LuckData { luckId, luckType, fateLuckGrade, prefixs }`
- `WorldUnitBase.CreateLuck(luckId) / GetLuck(id) / DestroyLuck(luck)`
- 可做：加/删先天气运、后天气运、逆天改命
- 注意：气运效果在 `RoleEffect` 表，加错 ID 可能无效但不一定报错

### 3. 装备自动穿戴
- `WorldUnitBase.CreateEquip(soleID) / DestroyEquip(soleID) / IsEquipProps(soleID)`
- `UnitInfoData.GetAllEquipPropsSoleID()`
- 可做：加完武器直接穿上、一键换装

### 4. 已学武技的管理
- `UnitInfoData.AddMartialExp(id, exp)`、`DelActionMartial(id)`、`GetActionMartial(MartialType)`
- 可做：给已学武技灌经验、遗忘武技、列出已学武技（含真实名字）
- 局限：**新建**武技仍未解决（见第三节）

### 5. 任务与大地图事件
- `AddTask(int id) / GetTask / DelTask`、`WorldMgr.mapEvent.AddGridEvent(point, id)`
- 可做：一键领取任务、在脚底生成指定事件

### 6. 战斗内
- `g.events.On(EBattleType.UnitHitDynIntHandler, ...)` 改 `dynV.baseValue` → 无敌/秒杀
- `SceneType.battle.unit.CreateUnitMonst / CreateUnitHuman`
- 可做：战斗无敌、改伤害倍率
- 风险：`Il2CppSystem.Action` 注册回调，写错会崩战斗

### 7. 传送与时间
- `UnitInfoData.SetPoint(Vector2Int)` / `GetPoint()`
- `WorldRunMgr.AddDay(day, isAutoRun)` —— 会触发月度结算，跨月可能连带动荡

### 8. 存档
- `DataMgr.SaveData(Action<bool> call)` —— 改完可主动存档

## 三、明确做不了 / 高风险

| 项目 | 原因 |
|---|---|
| 武技全量名表 | **数据不存在**。`ItemSkill` 300 行只是「类型×境界×层」价格模板，无名字字段；武技名由 `BattleSkillPrefixName`（400 前缀字）+ 类型运行时合成，逐存档不同 |
| 直接读 `growItemRequire` | 类型是 `Il2CppStructArray<int>`，C# 5 编译器报 CS0570，只能退用同行 `itemShowA` 字符串 |
| 离线改存档 | 全部 `.cache` 加密（统一 16 字节头 `1b8bg-/%ePe]P[-/`），无公开格式 |
| 新建 NPC / 改立绘 / 换 UI | 需要 Unity 资源管线重建 AssetBundle（`ResBuildABProject`），不是运行时能做的 |
| 直接改 `lover` 数组 | 会绕过双向关系与缓存一致性，已改用官方 `UnitActionRoleMarry` |

## 四、代码本身还缺的工程项

| 缺口 | 影响 | 建议 |
|---|---|---|
| 端口写死 `47653` | 冲突只能改代码重编 | 端口读 `MelonPreferences`，并提供 `/api/port` |
| 热键写死 F1-F10 | 与别的 mod 冲突 | 可配置热键 |
| 没有前端错误上报 | 出错只进 `Latest.log` | 状态接口带 `lastError` 字段 |
| `_npcsJson` 跨存档不刷新 | 换档后 NPC 名册可能陈旧 | 监听存档加载事件清缓存 |
| 无操作审计 | 改了什么没留痕 | 每次 action 写一行日志文件 |
| 图鉴数据版本固定 | 游戏更新后可能对不上 | 记录生成时的 `CacheFixVer`，页面显示 |

## 五、建议的下一步（三选一）

1. **宗门面板** — 资源/建筑/成员，接口最完整，可玩性直接
2. **气运面板** — 加/删气运，配合已有图鉴查名字
3. **工程加固** — 端口热键可配置 + 错误回传 + 存档切换清缓存

> 注：所有结论基于当前游戏版本（`CacheFixVer` = 154）。游戏更新后需重新导出程序集核对。
