# 八荒工具箱 · GGBH Toolbox

《鬼谷八荒》(Tale of Immortal) 的 MelonLoader 模组：**游戏内热键** + **本地网页控制台** + **离线道具图鉴**。

全部通过游戏自身 API 改数据，不直接读写存档文件，不联网。

> ⚠️ 仅用于单机存档，改数值前请自行备份。本项目不包含游戏本体，也不分发游戏资源文件。

## 功能

| 模块 | 说明 |
|---|---|
| 状态 | 道号、境界、气血/灵力/体力/护体/精力/心情、年龄、寿元、当前坐标 |
| 回满 | 一键补满全部资源 |
| 灵石 / 修为 / 资质 / 寿元 | 数值可自定义 |
| 突破 | 官方命令 `gradePhaseUp_0`，成功率与材料由游戏判定 |
| 突破材料 | 自动列出下一境界所需材料，支持一键补齐 |
| 道具 / 武器 | 全量道具表搜索，支持「输入名字回车直接添加」 |
| 背包 | 格子上限改 999；按类型/价值/品阶/叠加条件一键清理 |
| 宗门 | 灵石/声望/信仰/忠诚/药材/矿材/繁荣/大阵，可读可写 |
| 气运 | 1167 条气运池，带词条描述；可添加、移除、复制模板自定义 |
| 伴侣 | 配偶与道侣列表，自定义好感、给对方加修为 |
| 结为道侣 | 官方流程 + 强制写入（直接改双向关系）两种模式 |
| 地图 | 解锁全图（200×200）、双击左键传送、坐标传送 |
| 战斗 | 右上角开关：自动攻击、无 CD/无限技能 |
| 掉落 | 战斗结束自动发放灵石 + 稀有材料 |
| 图鉴 | 3222 件道具全名索引，离线可查 |

## 安装

1. 游戏已安装 [MelonLoader](https://github.com/LavaGang/MelonLoader)（0.5.x）
2. 把 `release/` 里的两个文件复制到 `鬼谷八荒\Mods\`：
   - `GGBH_Toolbox.dll`
   - `八荒控制台.html`
3. 启动游戏

## 使用

| 按键 / 位置 | 功能 |
|---|---|
| 右上角「自动攻击」 | 每 0.35 秒自动放武技 |
| 右上角「无CD」 | 全技能零冷却、零蓝耗 |
| `F8` | 用默认浏览器呼出网页控制台 |
| `Ins` | 热键总开关 |
| `F9` | 帮助 |
| `F1` | 回满 |
| `F2` | 灵石 +100000 |
| `F3` | 修为 +5000 |
| `F4` | 资质 +10 |
| `F5` | 状态提示 |
| `F10` | 突破瓶颈 |

网页控制台：`http://127.0.0.1:47653/`，或直接双击 `八荒控制台.html`（图鉴页离线可用）。
服务只监听 `127.0.0.1`，指令走白名单，局域网访问不到。

## 战斗：自动攻击 / 无 CD

- 开关画在游戏**右上角**（IMGUI 叠加，不依赖预制体）
- 自动攻击调 `UnitPlayerInputCtrl.UseSkill(MartialType.SkillLeft)`，走游戏自己的技能释放流程
- 无 CD 每 0.2 秒遍历 `UnitCtrlBase.skills`，把 `SkillDataAttack.cd` 与 `mpCost` 归零
- 两者都在 `SceneType.battle == null` 时自动跳过，不在战斗里不会空转

## 背包

- **格子 999**：`propGridNum` 是 getter 驱动的 `DynInt`，写 `baseValue` 无效，必须用 `SetOffestFixVal`
- **清理**：类型（装备/道具/材料/丹符）+ 价值上限 + 品阶上限 + 是否含叠加，可组合

## 地图

坐标换算链（踩了很多坑才找对）：

```csharp
Camera cam = SceneType.map.cameraCtrl.ca;
Vector3 sp = new Vector3(mouse.x, mouse.y, -cam.transform.position.z);
Vector3 wp = cam.ScreenToWorldPoint(sp);
Vector2Int grid = SceneType.map.world.WorldToPoint(new Vector2(wp.x, wp.y));
```

传送优先走官方 `UnitActionMovePlayer`；跨图/超距被拒时兜底 `SetPoint`。

误触防护：`MapWorldMgr.IsCanMove()` + `EventSystem.IsPointerOverGameObject()` 两道闸门。

## 从源码构建

环境：Windows + .NET Framework 自带的 `csc.exe` + 游戏本体（提供引用程序集）。

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1          # 只编译
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Install # 编译并安装
```

首次构建会从 `MelonLoader\Managed` 复制引用程序集到 `refs\`，
并用 Mono.Cecil 重写元数据到 `refs_fixed\`（旧版 C# 5 `csc` 读不了部分 Unity 互操作程序集，报 CS0008）。

### 重新生成图鉴数据

仓库不带 `dist/catalog_data.js`（内容由游戏配置生成）：

```powershell
python tools\gen_catalog.py "<游戏目录>\Mod\modFQA\配置修改教程\配置（只读）Json格式" dist\catalog_data.js
```

## 已知限制

- **武技没有固定名表**：`ItemSkill` 只有 300 行「类型×境界×层」价格模板，无名字字段，武技名由前缀字运行时合成。
- **官方「结为道侣」流程调不起来**：`CreateAction` 返回 0 只代表动作创建，关系未建立；已提供「强行写入」。
- **改掉落生成函数会卡死**：`ConfGameItemReward.GetItems` 调用频率高，每次返回多条会雪崩，已改为战后直接发奖励。
- **Harmony 无法给带 `Vector2Int` 参数的方法挂 Postfix**（IL2CPP marshalling 失败），地图逻辑改为直接读状态。
- 端口 47653 写死；图鉴数据是配置快照，游戏更新后需重新生成。

## 免责声明

本项目为个人学习用途，与游戏开发商无关。使用修改工具可能影响游戏体验或存档稳定性，后果自负。
