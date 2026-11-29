# 八荒工具箱 · GGBH Toolbox

《鬼谷八荒》(Tale of Immortal) 的 MelonLoader 模组。提供**游戏内热键**、**本地网页控制台**和**离线道具图鉴**。

所有操作都通过游戏自身的 API 完成（`RewardPropMoney` / `AddExp` / `DynInt` / `UnitActionRoleMarry` 等），
不直接读写存档文件，不联网。

> ⚠️ 仅用于单机存档，改数值前请自行备份。本项目不包含游戏本体，也不分发游戏资源文件。

## 功能

| 模块 | 说明 |
|---|---|
| 状态 | 道号、境界、气血/灵力/体力/护体/精力/心情、年龄、寿元 |
| 回满 | 一键补满全部资源 |
| 灵石 / 修为 / 资质 / 寿元 | 数值可自定义 |
| 突破 | 调用官方命令 `gradePhaseUp_0`，成功率与材料由游戏判定 |
| 突破材料 | 自动列出下一境界所需材料，支持一键补齐 |
| 道具 / 武器 | 全量道具表搜索，支持「输入名字回车直接添加」 |
| 宗门 | 灵石/声望/信仰/忠诚/药材/矿材/繁荣/大阵，可读可写 |
| 伴侣 | 配偶与道侣列表，自定义好感、给对方加修为 |
| 结为道侣 | 官方流程 + 强制写入（直接改双向关系）两种模式 |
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

## 从源码构建

环境：Windows + .NET Framework 自带的 `csc.exe` + 游戏本体（提供引用程序集）。

```powershell
# 只编译，产物在 out\
powershell -ExecutionPolicy Bypass -File .\build.ps1

# 编译并安装到 Mods\
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Install
```

首次构建会：

1. 从 `MelonLoader\Managed` 复制引用程序集到 `refs\`
2. 用 Mono.Cecil 重写元数据到 `refs_fixed\`（旧版 C# 5 `csc` 读不了部分 Unity 互操作程序集，会报 CS0008）
3. 编译并可选安装

### 重新生成图鉴数据

仓库不带 `dist/catalog_data.js`（内容由游戏配置生成）。需要时：

```powershell
python tools\gen_catalog.py "<游戏目录>\Mod\modFQA\配置修改教程\配置（只读）Json格式" dist\catalog_data.js
```

不生成也能构建，只是图鉴页会提示数据缺失。

## 目录结构

```
src/GGBHToolbox/ModMain.cs   mod 全部逻辑（热键 + HTTP 服务 + 业务）
src/Fixer.cs                 Cecil 元数据规范化工具
src/Dump.cs                  游戏程序集 API 导出工具
tools/gen_catalog.py         从游戏配置生成图鉴数据
dist/八荒控制台.html         页面模板（含 /*__CATALOG__*/ 占位符）
build.ps1                    构建脚本
docs/gap-report.md           与游戏接口的差距盘点
release/                     可直接使用的成品
```

## 已知限制

- **武技没有固定名表**。`ItemSkill` 只有 300 行「类型×境界×层」价格模板，没有名字字段；
  武技名是运行时用 `BattleSkillPrefixName` 的前缀字拼出来的，逐存档不同。所以没有做武技浏览。
- **官方「结为道侣」流程调不起来**。`CreateAction` 返回 0 只代表动作对象创建成功，关系并未建立。
  提供了「强行写入」替代（直接改双向 `lover` 与好感），已实测游戏内生效且能存进存档。
- **端口 47653 写死**，冲突需改 `PORT` 常量重编。
- 图鉴数据是本地配置快照，游戏更新后需重新生成。

## 免责声明

本项目为个人学习用途，与游戏开发商无关。使用修改工具可能影响游戏体验或存档稳定性，
后果自负。请勿用于联机或商业用途。
