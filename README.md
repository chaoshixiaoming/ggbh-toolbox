# 八荒工具箱 · GGBH Toolbox

《鬼谷八荒》(Tale of Immortal) 的 MelonLoader 模组：**游戏内热键** + **本地网页控制台** + **离线道具图鉴**。

全部通过游戏自身 API 改数据（`RewardPropMoney` / `AddExp` / `DynInt` / `UnitActionMovePlayer` 等），
不直接读写存档文件，不联网。

> ⚠️ 仅用于单机存档，改数值前请自行备份。本项目不包含游戏本体，也不分发游戏资源文件。

## 功能

| 模块 | 说明 |
|---|---|
| 状态 | 道号、境界、气血/灵力/体力/护体/精力/心情、年龄、寿元、当前坐标 |
| 回满 | 一键补满全部资源 |
| 灵石 / 修为 / 资质 / 寿元 | 数值可自定义 |
| 突破 | 官方命令 `gradePhaseUp_0`，成功率与材料由游戏判定 |
| 突破材料 | 自动列出下一境界所需材料，支持一键补齐 |
| 道具 / 武器 | 全量道具表（3222 条有名字），支持「输入名字回车直接添加」 |
| 宗门 | 灵石/声望/信仰/忠诚/药材/矿材/繁荣/大阵，可读可写 |
| 气运 | 1167 条气运池，带词条描述；可添加、移除、复制模板自定义 |
| 伴侣 | 配偶与道侣列表，自定义好感、给对方加修为 |
| 结为道侣 | 官方流程 + 强制写入（直接改双向关系）两种模式 |
| 地图 | 解锁全图（200×200）、双击左键传送、坐标传送 |
| 图鉴 | 3222 件道具全名索引，离线可查 |

## 安装

1. 游戏已安装 [MelonLoader](https://github.com/LavaGang/MelonLoader)（0.5.x）
2. 把 `release/` 里的两个文件复制到 `鬼谷八荒\Mods\`：
   - `GGBH_Toolbox.dll`
   - `八荒控制台.html`
3. 启动游戏

## 使用

| 按键 | 功能 |
|---|---|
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

## 地图

- **解锁全图**：逐格写入已探索与可见，200×200 共 4 万格，执行时会有几秒卡顿，可重复执行（`新开 0 格` 表示本来就全开）
- **双击传送**：大地图上双击左键，传送到指向的格子
- **坐标传送**：页面里直接输入 X/Y

坐标换算链（这是踩了很多坑才找对的）：

```csharp
Camera cam = SceneType.map.cameraCtrl.ca;              // 地图专用相机
Vector3 sp = new Vector3(mouse.x, mouse.y, -cam.transform.position.z);
Vector3 wp = cam.ScreenToWorldPoint(sp);
Vector2Int grid = SceneType.map.world.WorldToPoint(new Vector2(wp.x, wp.y));
```

传送优先走官方 `UnitActionMovePlayer`（近距离返回 0）；跨图/超距会被拒绝（返回 2），
此时兜底 `UnitInfoData.SetPoint` 直接改坐标。

**防误触**：双击是全局输入，背包等 UI 上也会被捕捉。现在有两道闸门——
`MapWorldMgr.IsCanMove()` 与 `EventSystem.IsPointerOverGameObject()`。

## 气运

- 气运池 1167 条，带 `tips` 词条描述，可按名字/ID/描述搜索
- 添加 / 移除走官方 `UnitActionLuckAdd` / `UnitActionLuckDel`
- **自定义**：复制任意现有气运的 effect 串，换 ID 与新名字后注册进运行时配置表

> 真正"凭空造效果"需要往 `RoleEffect` 表加条目，属于配置 mod 范畴，运行时做不到。

## 从源码构建

环境：Windows + .NET Framework 自带的 `csc.exe` + 游戏本体（提供引用程序集）。

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1          # 只编译
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Install # 编译并安装
```

首次构建会：

1. 从 `MelonLoader\Managed` 复制引用程序集到 `refs\`
2. 用 Mono.Cecil 重写元数据到 `refs_fixed\`（旧版 C# 5 `csc` 读不了部分 Unity 互操作程序集，报 CS0008）
3. 编译并可选安装

### 重新生成图鉴数据

仓库不带 `dist/catalog_data.js`（内容由游戏配置生成）。需要时：

```powershell
python tools\gen_catalog.py "<游戏目录>\Mod\modFQA\配置修改教程\配置（只读）Json格式" dist\catalog_data.js
```

不生成也能构建，只是图鉴页会提示数据缺失。

## 目录结构

```
src/GGBHToolbox/ModMain.cs   mod 全部逻辑
src/Fixer.cs                 Cecil 元数据规范化工具
src/Dump.cs                  程序集类型导出
src/MethodSearch.cs          方法名搜索
src/FieldScan.cs             字段/属性类型扫描
tools/gen_catalog.py         从游戏配置生成图鉴数据
dist/八荒控制台.html         页面模板（含 /*__CATALOG__*/ 占位符）
build.ps1                    构建脚本
docs/gap-report.md           与游戏接口的差距盘点
docs/coverage-audit.md       内容覆盖度审计
release/                     可直接使用的成品
```

## 已知限制

- **武技没有固定名表**。`ItemSkill` 只有 300 行「类型×境界×层」价格模板，无名字字段；
  武技名由 `BattleSkillPrefixName` 的前缀字运行时合成，逐存档不同。因此没做武技浏览。
- **官方「结为道侣」流程调不起来**。`CreateAction` 返回 0 只代表动作对象创建，
  关系并未建立。已提供「强行写入」替代（改双向 `lover` 与好感），实测游戏内生效且能存进存档。
- **Harmony 无法给带 `Vector2Int` 参数的方法挂 Postfix**（IL2CPP 下 marshalling 失败），
  地图相关逻辑因此全部改为直接读游戏状态。
- **端口 47653 写死**，冲突需改 `PORT` 常量重编。
- 图鉴数据是本地配置快照，游戏更新后需重新生成。

## 免责声明

本项目为个人学习用途，与游戏开发商无关。使用修改工具可能影响游戏体验或存档稳定性，
后果自负。请勿用于联机或商业用途。
