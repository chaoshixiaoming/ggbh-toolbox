# 内容覆盖度审计

审计对象：`Mod\modFQA\配置修改教程\配置（只读）Json格式`（游戏版本 CacheFixVer=154）
审计目的：确认模组对游戏内**道具、武技、其他内容**的覆盖是否完整。

## 一、道具

| 指标 | 数值 |
|---|---|
| `ItemProps` 总条数 | **3295** |
| 能显示中文名 | **3222（97.8%）** |
| 缺中文名 | 73 |

### 缺失的 73 条是什么

逐条查证：它们的名字键（如 `item_name1011021`）在 `LocalText` 里**既不在 key 也不在 id**，
即**游戏自身就没有为它们准备中文名**，不是本项目漏抓。

按类型分布：

| 类型 | 数量 |
|---|---|
| 道具（type=6） | 42 |
| 装备（type=3） | 12 |
| 书籍（type=2） | 8 |
| 丹符（type=1） | 7 |
| 材料（type=5） | 3 |
| 货币（type=0） | 1 |

ID 区间 `10051 ~ 8103531`，零散分布，判断为**废弃条目或未启用内容**。

### 全量道具按类型

| 类型 | 数量 |
|---|---|
| 丹符 | 1357 |
| 道具 | 856 |
| 材料 | 523 |
| 装备 | 394 |
| 特殊 | 140 |
| 书籍 | 11 |
| 货币资源 | 10 |
| 未知 | 4 |
| **合计** | **3295** |

### 子表与主表的一致性

20 个 `Item*` 子表中，`ItemBook / ItemChest / ItemFate / ItemFunction / ItemGloom / ItemHerbal /
ItemHobby / ItemHorse / ItemLotusSeed / ItemMapSearch / ItemRarityMaterials / ItemTransfer /
ItemTreasureMap` 的 id **全部包含在主表内**，没有游离条目。

例外（属正常，键的含义不同）：
- `ItemSkill`（300 行）是按「类型×境界×层」索引的模板，不是道具 ID
- `ItemType`（130 行）是类型字典
- `ItemChestDrops` / `ItemLevelDesc` / `ItemPillSpRequire` 是关联表，非道具
- `ItemPill` 有 1 个 id 不在主表内（疑似例外条目）

**结论：道具侧已完整覆盖，缺失仅来自游戏自身无本地化。**

## 二、武技

| 指标 | 数值 |
|---|---|
| `ItemSkill` 模板行数 | **300** |
| 类型（skillType） | 1~5（武技/灵技/身法/心法/绝技） |
| 境界（grade） | 1~10 |
| 层（level） | 1~6 |
| 唯一组合 | **300 = 5×10×6，无缺口** |
| 模板是否有名字字段 | **没有** |

`BattleSkillBase` 另有 **2044** 条战斗技能定义，同样**没有名字字段**
（字段只有 mainSkill / className / weaponType / magicType / phycialDmg / missileID …）。

### 结论

武技的**结构数据是完整的**（300 个组合一个不缺），但游戏**没有为武技准备固定名字表**：
名字由 `BattleSkillPrefixName` 的 400 个前缀字在运行时合成，逐存档、逐掉落不同。

所以"把全部武技名字列出来"在数据层面**不可能实现**，这不是遗漏，是设计如此。
模组目前的做法：隐藏按 ID 列举的武技面板，接口返回明确说明。

## 三、其他内容

| 系统 | 模组状态 |
|---|---|
| 玩家状态 / 资源 | ✅ 已覆盖 |
| 突破 / 突破材料 | ✅ 已覆盖（材料取 `RoleGrade` 下一行） |
| 宗门（资源/繁荣/忠诚/大阵） | ✅ 已覆盖 |
| 伴侣（配偶/道侣/好感/修为） | ✅ 已覆盖 |
| 强行结为道侣 | ✅ 已覆盖并实测 |
| 道具发放 | ✅ 已覆盖 |
| 图鉴（离线） | ✅ 3222 条 |

尚未覆盖（数据存在、功能未做）：

| 系统 | 可用接口 |
|---|---|
| 气运（先天气运/逆天改命） | `LuckData` + `CreateLuck` / `DestroyLuck` |
| 任务 | `AddTask` / `GetTask` / `DelTask` |
| 大地图事件 | `mapEvent.AddGridEvent` |
| 装备自动穿戴 | `CreateEquip` / `DestroyEquip` |
| 已学武技管理 | `AddMartialExp` / `DelActionMartial` |
| 战斗内（伤害/无敌） | `EBattleType.UnitHitDynIntHandler` |
| 传送 | `SetPoint` |

## 总结

- **道具：完善**（3222/3295，缺的 73 条游戏自己没名字）
- **武技：结构完整、名字不存在**，属游戏设计限制
- **其他：已实现的模块都完整；未实现的是功能缺口，不是数据缺口**
