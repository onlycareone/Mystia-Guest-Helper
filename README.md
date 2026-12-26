# 稀客助手 GuestTag — 东方夜雀食堂稀客推荐插件

> **版本：v4.0.0**  
> 适用游戏：**Touhou Mystia Izakaya（东方夜雀食堂，Steam Windows 64 位）4.4.0e**  
> 加载器：BepInEx 6（IL2CPP）；**全新安装请直接下载完整安装包，不需要另外装 BepInEx。**
>
> 发布页：<https://github.com/onlycareone/Mystia-Guest-Helper/releases>  
> 问题反馈：<https://github.com/onlycareone/Mystia-Guest-Helper/issues>

---

## 一、先看这一页

**稀客助手**会在夜间营业时，把当前在场稀客的喜好、厌恶、预算和推荐套餐显示在屏幕侧边的半透明面板里，帮助你决定“做什么菜、加什么料、配哪杯酒”。

它主要做这些事：

- 识别在场稀客，显示其菜品喜好、厌恶、酒水喜好与预算；
- 按游戏的真实评分规则实时计算套餐：已解锁菜谱、背包主料/加料、今晚带入的厨具、酒水库存、剩余预算、当前点单条件与每日流行趋势都会参与；
- 优先显示任务书委托的指定菜；如果是点单气泡里的指定菜任务，也会置顶并标注 `[⭐ 专属任务必点]`；
- 任务菜之后继续列出其他可达 4 分的完美套餐；
- 如果背包里没有命中酒水点单的酒，仍会推荐菜和加料，并明确标注“无匹配酒·仅推荐菜”；这种兜底不标完美、4 分或符卡，只计菜价；
- 没有 4 分组合时，如实显示当前最高分和“上限几分”，不伪造 4 分；
- 上菜、结算、符卡可用性检查会记录下来，推荐计算也会保存到本地 JSONL 文件，方便排查问题；
- **不修改游戏存档，不自动做菜、不自动上菜、不自动交付任务。**

> **重要：** 面板上的 `▶完美·符卡` 是插件按当前数据计算出的“这套菜、酒、加料能得到的分数”。实际结算还受游戏内当期状态影响；**请按推荐原样配齐加料和酒水**，临时替换加料可能让分数从 4 分降到 3 分（原因和例子见[常见问题](#九常见问题排查)）。

---

## 二、下载哪个文件

打开 [Releases 发布页](https://github.com/onlycareone/Mystia-Guest-Helper/releases)，在 **v4.0.0** 下面下载：

| 文件 | 用途 | 谁需要下载 |
| --- | --- | --- |
| **`GuestTag-v4.0.0.zip`** | 完整安装包：BepInEx 6 运行时 + 插件 + 数据文件 | **普通玩家只下这个** |
| `SHA256SUMS.txt` | 上面压缩包的 SHA-256 校验值 | 想核对下载文件完整性的人 |
| `GuestTag-source-v4.0.0.zip` | 源码包（`.cs` / `.csproj`、源码说明） | 想阅读或自行编译代码的人 |

**不要**点 GitHub 页面上的 `Code → Download ZIP`，那是仓库源码，不是安装包；**不要**下载旧版的 `GuestTag.zip` 或 `GuestTag-final.zip`；**不要**只把压缩包拖进 `BepInEx\plugins`。

版本核对：启动日志里应看到 `Mystia Guest Tag v4.0.0 载入中……` 和 `Loading [Mystia Guest Tag 4.0.0]`。如果你看到的版本号不是 4.0.0，说明游戏目录里还留着旧 DLL，请按[更新与旧版清理](#七更新安装与清理旧版)处理。

> **2026-12-26 同版修正：** 当背包里没有命中稀客酒水点单的酒时，面板不再整条空白：会继续按菜侧点单、真实标签优先级、已解锁菜谱、厨具、主料库存和剩余预算推荐菜与加料，并标注“无匹配酒·仅推荐菜”；不标完美、4 分或符卡，预算只计菜价。版本号仍为 v4.0.0；2026-12-24 的同版修正已应用游戏的标签优先级（`SolveTagPriority`），修复加料后部分标签被游戏压制、面板按并集预测 4 分而实际 3 分的问题；2026-12-22 同版修正已包含 `Id=0` 的稀客莉格露显示修复与负数点单标签评分修复。之前下载过 v4.0.0 的话，请重新下载并按上面的 `SHA256SUMS.txt` 核对哈希。

---

## 三、安装前准备（每一步都确认一下）

### 3.1 确认游戏版本

1. 打开 Steam → 库 → 找到 **Touhou Mystia Izakaya**。
2. 看游戏是否已更新到 **4.4.0e**。可以在游戏主菜单/标题画面查看版本号，或对照 Steam 更新记录。
3. 本插件面向 4.4.0e 编译。游戏本体更新后，旧的运行时 DLL 名称或内存结构可能变化，**更新游戏后请先看 Releases 是否发布了对应版本**；不要用旧插件硬套新版本。

### 3.2 彻底关闭游戏

- 在 Steam 里确认按钮显示“开始游戏”而不是“停止”；
- 保险起见，在任务管理器里确认没有 `Touhou Mystia Izakaya.exe` 残留进程；
- 安装过程中不要启动游戏，不要开着压缩包里的 DLL 边玩游戏边覆盖。

### 3.3 找到真正的游戏根目录

Steam → 库 → 右键 **Touhou Mystia Izakaya** → **管理** → **浏览本地文件**。

打开后应该能直接看到这些文件：

```text
Touhou Mystia Izakaya.exe
GameAssembly.dll
UnityPlayer.dll
```

**这个文件夹就是“游戏根目录”**。安装包里的文件要放在这里，与 `Touhou Mystia Izakaya.exe` 平级（不是放进 `BepInEx` 里面，也不是放进 `src` 或 `data` 文件夹）。

> 建议路径中不要带太长、太特殊的符号；如果遇到权限或解压问题，可把整个游戏移动到简单路径后再试，或在 Steam 中重新定位到该路径。

### 3.4 备份（强烈建议）

- 如果你从没装过 Mod：跳过，继续看下一节。
- 如果游戏目录里已经有 `BepInEx` 文件夹、`winhttp.dll` 等：先把下面几项复制到游戏目录外的备份文件夹（例如桌面 `夜雀助手备份`）：
  - `BepInEx\`
  - `winhttp.dll`
  - `doorstop_config.ini`
  - `.doorstop_version`
- 也可以只备份 `BepInEx\plugins` 和 `BepInEx\config`，但整份 `BepInEx` 更保险。这样安装失败时直接把原文件夹复制回来即可恢复原来的 Mod 环境。

### 3.5 确认没有旧版插件

进入 `BepInEx\plugins`，查看下面**整个文件夹树**里有没有旧的：

- `MystiaGuestTag.dll`
- `GuestTag.dll`

只要有，先**移出 `BepInEx\plugins` 文件夹**（例如移到桌面备份文件夹）。BepInEx 会递归加载 `plugins` 下所有子目录里的 DLL，如果新旧两个同时存在，会出现版本错乱、重复加载或直接报错。正确状态是：**整个 `BepInEx\plugins` 树里只有一个 `GuestTag.dll`**。

---

## 四、情况 A：从没装过 Mod 的全新安装（按顺序照做）

> 适用条件：游戏根目录中**没有** `winhttp.dll`、`doorstop_config.ini`、`BepInEx` 文件夹。  
> 如果你的游戏目录里已经有这些文件，请直接看[第五节：已有 BepInEx 时怎么装/更新](#五情况-b已经装过-bepinex-或更新版本)。

### 第一步：下载完整包

在 [Releases](https://github.com/onlycareone/Mystia-Guest-Helper/releases) 下载 `GuestTag-v4.0.0.zip`（约 38 MB）。

### 第二步：核对 SHA-256（可选但推荐）

下载 `SHA256SUMS.txt` 到同一文件夹，在开始菜单搜索 `PowerShell` 打开，切换到下载目录后执行：

```powershell
Get-ChildItem .\GuestTag-v4.0.0.zip | Get-FileHash -Algorithm SHA256
Get-Content .\SHA256SUMS.txt
```

比较输出的哈希字符串与 `SHA256SUMS.txt` 中 `GuestTag-v4.0.0.zip` 那一行是否一致（不区分大小写）。不一致通常表示下载中断或文件损坏，重新下载即可。

### 第三步：把压缩包内容解压到游戏根目录

1. 右键 `GuestTag-v4.0.0.zip` → **全部解压缩 / 解压到文件夹**。
2. 打开解压后的文件夹，**选中里面所有顶层文件和文件夹**：`BepInEx`、`dotnet`、`winhttp.dll`、`doorstop_config.ini`、`.doorstop_version`、`README.md`、`BUILD-INFO.txt` 等。
3. 把它们**复制/移动到游戏根目录**（与 `Touhou Mystia Izakaya.exe` 同一层）。
4. 如果 Windows 弹出“替换或跳过文件”，仅在**全新安装**时应选择替换；若你已有 BepInEx 或其他 Mod，请停止并看第五节，**不要直接覆盖旧 BepInEx**。

也可以直接把 zip 里的内容解压到游戏根目录，但注意不是把 `GuestTag-v4.0.0.zip` 或解压时的 `GuestTag-v4.0.0` 文件夹整个丢进 `BepInEx\plugins`。

### 第四步：核对目录结构

装好后，游戏根目录**至少**应该长这样（`interop`、`cache`、`LogOutput.log` 等在第一次启动后才会自动生成）：

```text
Touhou Mystia Izakaya\
├─ Touhou Mystia Izakaya.exe       ← 游戏本体，安装包不会替换
├─ GameAssembly.dll
├─ UnityPlayer.dll
├─ winhttp.dll                     ← 安装包带来的 BepInEx 入口
├─ doorstop_config.ini             ← 安装包带来的
├─ .doorstop_version               ← 安装包带来的
├─ dotnet\                         ← 安装包带来的 .NET 运行时
├─ BepInEx\
│  ├─ core\
│  ├─ unity-libs\
│  ├─ config\
│  │  ├─ BepInEx.cfg
│  │  ├─ DrinkData.json
│  │  ├─ EasterEgg.json
│  │  ├─ GuestPreferenceData.json
│  │  ├─ IngredientData.json
│  │  └─ RecipeData.json
│  └─ plugins\
│     └─ GuestTag.dll              ← 插件本体：只能在这里放一个
├─ BUILD-INFO.txt
├─ README.md
└─ ...
```

自检要点：

- `BepInEx\plugins\GuestTag.dll` 必须存在；
- `BepInEx\config\` 里要有 `DrinkData.json`、`GuestPreferenceData.json`、`IngredientData.json`、`RecipeData.json`（`EasterEgg.json` 一并保留）；
- `BepInEx\plugins` 中不要再有 `plugins\MystiaGuestTag\MystiaGuestTag.dll` 之类的旧版；
- 缺少 `BepInEx\core`、`dotnet` 或 `winhttp.dll` 时，说明压缩包没解压完整，重新解压即可。

### 第五步：第一次启动

1. 从 Steam 正常启动游戏（不要直接从压缩包或 `dotnet` 里启动）。
2. **首次启动可能比平时慢**，因为 BepInEx 要初始化 IL2CPP，并生成 `BepInEx\interop`、`cache` 等。耐心等游戏进入主菜单；不要连续点击。
3. 本安装包默认关闭 BepInEx 的黑色控制台窗口（`BepInEx\config\BepInEx.cfg` 的 `[Logging.Console] Enabled = false`）。如果你看到黑色控制台，说明你原来的 BepInEx 配置启用了它：**不要直接点控制台右上角的关闭按钮**（旧配置可能把关闭窗口设为退出游戏）；可以进入游戏后先继续，退出后再把该项改为 `false`。详情见[常见问题](#九常见问题排查)。

### 第六步：看日志确认加载成功

打开 `<游戏根目录>\BepInEx\LogOutput.log`（记事本或 VS Code 都可以），搜索 `Mystia Guest Tag`，应当能看到类似：

```text
Loading [Mystia Guest Tag 4.0.0]
Mystia Guest Tag v4.0.0 载入中……
[GuestTag] 本地数据已加载：200 道菜 / 50 款酒 / 69 位稀客 / 139 种食材
[GuestTag] 订单事件钩子已挂载：OrderController.AddOrder
[GuestTag] 上菜评价钩子已挂载：GuestsManager.EvaluateOrder
[上菜记录] 结算结果钩子已挂载：SpecialGuestsController.PostEvaluation
[上菜记录] 结算结果钩子已挂载：NormalGuestsController.PostEvaluation
[GuestTag] 今晚厨具（来源：CookSystemManager 全部厨具）：……
Mystia Guest Tag 已就绪：……
```

这些行证明 BepInEx 已加载插件、数据表读取成功、上菜记录钩子已挂载。

> 数据表的菜/酒/稀客数量可能随游戏版本或你导出的数据略有不同，不必和示例数字完全一致；关键是出现“本地数据已加载”和“已就绪”。

### 第七步：进营业确认面板

1. 读取存档或开始游戏，正常进入**夜晚营业**。
2. 等到稀客坐下，屏幕侧边（默认中左）会出现半透明面板，标题类似 `稀客助手 · 已显示 1-1/3 位`（没有稀客时会显示空闲提示）。
3. 如果看不到面板，先按一次 **F10**（可能是被隐藏了），再确认你看的是营业场景而不是白天。
4. 第一天营业时如果还没有稀客到店，面板可能不显示；等稀客进门即可。

---

## 五、情况 B：已经装过 BepInEx（或更新版本）

> 适用条件：游戏根目录里已有 `winhttp.dll`、`doorstop_config.ini`、`BepInEx`。这常见于你已经装过其他 Mod 或旧版稀客助手。  
> **不要**把完整包里的 `BepInEx\core`、`BepInEx\unity-libs`、`dotnet`、`winhttp.dll` 等覆盖到你现有的 BepInEx 上；保留你原来可用的 BepInEx 6（IL2CPP）运行时。

### 第一步：关闭游戏并备份

关闭游戏；把现有的 `BepInEx\plugins` 和 `BepInEx\config` 复制到桌面备份文件夹。

### 第二步：移走旧版插件

在 `BepInEx\plugins` 整个目录树中查找并**移走**以下旧文件（不是删除游戏本体）：

```text
BepInEx\plugins\MystiaGuestTag\MystiaGuestTag.dll    ← 旧版常见位置
BepInEx\plugins\GuestTag.dll                         ← 旧版扁平放置位置
```

同时检查 `plugins` 下其他子文件夹有没有旧的 `MystiaGuestTag.dll`。把它们移到桌面备份文件夹，使 `plugins` 中暂时没有旧版稀客助手。

### 第三步：从完整安装包只取这些文件

打开 `GuestTag-v4.0.0.zip`，只把下面这些复制到游戏根目录的对应位置：

1. 插件本体：
   - `BepInEx\plugins\GuestTag.dll` → `<游戏根目录>\BepInEx\plugins\GuestTag.dll`
2. 数据文件（复制到 `<游戏根目录>\BepInEx\config\`，同名就覆盖）：
   - `BepInEx\config\DrinkData.json`
   - `BepInEx\config\GuestPreferenceData.json`
   - `BepInEx\config\IngredientData.json`
   - `BepInEx\config\RecipeData.json`
   - `BepInEx\config\EasterEgg.json`

**以下文件不要覆盖你已有的：**

- `winhttp.dll`、`doorstop_config.ini`、`.doorstop_version`
- `dotnet\`、`BepInEx\core\`、`BepInEx\unity-libs\`
- `BepInEx\config\BepInEx.cfg`（你原来的 BepInEx 设置，可能还配置了其他 Mod）

如果你之前装过旧版稀客助手，`BepInEx\config\cc.mystia.guesttag.cfg` 可以保留（新版会继续读取旧设置；不认识的新键不影响启动），也可以把它移到备份文件夹，让新版在首次启动时自动生成默认配置。**不要**从 zip 里再复制一份旧 cfg 覆盖自己的配置。

> 完整包里的 `cc.mystia.guesttag.cfg` 不会预置；新版首次启动会自动按默认值创建。

### 第四步：启动并确认版本

启动游戏，查看 `BepInEx\LogOutput.log`：

- 必须出现 `Loading [Mystia Guest Tag 4.0.0]`；
- 如果还看到 `Loading [Mystia Guest Tag 1.7.2]` 或旧版日志，说明 `plugins` 里仍有旧 DLL，回到第二步重新清理；
- 其他 Mod 相关的报错与本插件无关，但如果日志中提示插件 GUID 冲突、重复插件，请检查是否同时留了两份稀客助手。

---

## 六、进入游戏后怎么用

### 6.1 基本操作

| 操作 | 效果 |
| --- | --- |
| **F10** | 显示 / 隐藏整个助手面板；营业和白天都可用来清屏。 |
| **F8** | 打开 / 关闭设置面板（滑条版，可直接调字号、宽度、透明度、显示人数等）。 |
| 鼠标**滚轮**停在面板上 | 当前稀客超过显示人数时分页，滚轮切换显示的稀客页；不会穿透缩放游戏镜头。 |
| 按住面板**标题栏**拖动 | 移动面板位置，松开后位置会写回配置，下次仍在原处。 |
| 面板上的 **`-` / `+`** | 调整“显示几位稀客”和“每人显示几条套餐”等数量；数量调整会写入配置。 |
| 点击**套餐行右侧的迷你滚动条** | 在同一稀客的多条套餐之间切换当前查看的套餐。 |

### 6.2 面板每一项怎么看

一位稀客的区块通常包含：

- **稀客名字**（彩色）与 **预算 ¥xxx**：这位客人这一顿最多能接受多少价位；推荐方案和酒水合计不会超过预算。
- **喜好 / 厌恶**：菜品喜好标签、菜品厌恶标签；下面是**酒水喜好**（橙色）。标签就是游戏口味词（如“和风”“清淡”“山珍”“甜”等）。
- **推荐套餐 1、2、3……**：每条都是一套完整组合，格式大致如下：

  ```text
  [推荐套餐 1] 菜名 (菜价) [合计: ¥总价] [厨具: 煮锅]
  [主料: 鱼+肉] [加料: 松露、月光草] ▶完美·符卡
  ```

  - `[合计: ¥总价]` = 这道菜（含加料后）和搭配酒水的总价；
  - `[主料: ...]` = 做这道菜需要放进锅里的主料；
  - `[加料: ...]` = **要额外添加的调味/加料食材；必须按列表加齐**才对应推荐分数；
  - `[无需加料]` = 这套菜按原配方即可，不用加东西；
  - `▶完美·符卡` = 按当前数据算出的可达 **4 分**的完美套餐；
  - `▶满意(上限3分)` 等 = 当前条件下凑不出 4 分时，插件显示实际可达的最高分和上限，并告诉你为什么只有这个分（例如缺少加料/厨具/酒水或点单条件不满足）；这不是报错，而是如实显示游戏上限。
- 任务相关的标记：
  - **任务书委托**：游戏任务本里“在营业中请某某品尝某道菜”的任务。面板会把这名稀客的委托菜排在第一行，金色高亮，并在后面继续列出其他 4 分完美套餐；
  - **气泡任务**：点单气泡里指定具体菜 + 具体酒的任务。显示 `[⭐ 专属任务必点]`，并给出任务酒和能加到的最高分；
  - 专属任务菜受游戏本身规则限制：气泡任务菜（NormalOrder）通常最多 3 分，只有任务书委托/彩蛋等特定规则下才可能到 4 分；面板不会为了好看虚标 4 分。
- **推荐酒水 / 专属任务配酒**：与菜配套的酒水列表。点单里要求“无酒精”时，对应的是带 `-1` 标签的无酒精饮品，不是“没有酒单”；请按面板指出的实际饮品选择。

> 面板上还有“等待稀客点单…”和“用餐中…”状态：稀客刚坐下还没点单、或已经上完菜正在吃时，不会显示过期推荐。

### 6.3 怎么按推荐做菜（重要）

1. **选对菜名，并注意厨具**：面板会写 `[厨具: 煮锅]` 等，必须用对应厨具做；
2. **主料和加料按列表放**：`[主料: ...]` 是必放主料；`[加料: ...]` 必须一并放入；`[无需加料]` 就不要画蛇添足；
3. **酒按对应行的推荐选**：每一行套餐对应它的那杯酒，不要把下一行的酒配过来；
4. **预算**：推荐器已保证菜+酒合计不超过稀客预算，但如果你手动更换成更贵的菜或酒，可能导致超预算而翻脸；
5. **每日流行趋势**：游戏每天有“流行·喜爱 / 流行·厌恶”标签，插件会实时读取当天流行并纳入评分。跨天或读档后重新看面板即可；旧推荐可能因为流行变化而过时；
6. **角色技能/彩蛋**：个别稀客或料理存在特殊判定（如彩蛋、剧情/战斗专属菜、每日流行反应等）；面板按实时数据和游戏规则计算，显示 `▶满意(上限N分)` 时如实表示当前上限，不是插件漏算。

---

## 七、更新安装与清理旧版

未来发布新版本（例如 v4.0.1）时：

1. 关闭游戏；
2. 备份 `BepInEx\config`（保留自己的设置和记录）；
3. 按[第五节](#五情况-b已经装过-bepinex-或更新版本)操作：移走旧 DLL → 放入新的 `BepInEx\plugins\GuestTag.dll` → 用新包里的数据 JSON 覆盖 `BepInEx\config` 下同名文件；
4. 启动后在 `LogOutput.log` 确认版本号是新版；
5. 不要同时保留 `GuestTag.dll` 和旧的 `MystiaGuestTag.dll`；不要在 `plugins` 下出现多个子目录副本。

**保留配置：** `cc.mystia.guesttag.cfg` 是你自己的设置，不随版本更新覆盖。若新版说明要求重置配置，关闭游戏后把该文件改名或移走，重启游戏会重新生成默认配置。

**回退旧版：** 关闭游戏 → 移走当前的 `GuestTag.dll` → 把备份的旧 `MystiaGuestTag.dll` 放回原位置（旧版通常放在 `BepInEx\plugins\MystiaGuestTag\`）→ 按旧版需要的配置恢复。当前 v4.0.0 的 `serve_data.jsonl`、`recommend_data.jsonl` 只是日志，删不删都不影响游戏存档。

---

## 八、配置说明

配置文件：`<游戏根目录>\BepInEx\config\cc.mystia.guesttag.cfg`  
修改前请**关闭游戏**；也可以在营业中按 **F8** 用设置面板调整，F8 的修改会直接保存。

下面是最常用的配置项（未提到的键保持默认即可；不同版本可能多出诊断键，不影响使用）：

| 配置段.键 | 默认值 | 说明 |
| --- | --- | --- |
| `[General] Enabled` | `true` | 总开关。改成 `false` 可完全关闭推荐、识别与面板。 |
| `[Logging] VerboseLog` | `false` | 调试日志。日常使用保持 `false`；排查问题时可改为 `true`，但日志会变多。 |
| `[UI] Corner` | `MiddleLeft` | 初始停靠位置：`TopLeft` / `MiddleLeft` / `BottomLeft` / `TopRight` / `MiddleRight` / `BottomRight`。拖拽过面板后以 `UI_X/UI_Y` 保存的位置为准。 |
| `[UI] PanelWidth` | `380` | 单列面板宽度（像素）。 |
| `[UI] FontSize` | `16` | 字号。屏幕小或嫌占地方可适当调小。 |
| `[UI] BackgroundAlpha` / `PanelOpacity` | `0.7` / `0.8` | 黑底不透明度和面板整体不透明度（0～1）。文字始终不透明。 |
| `[Display] MaxGuestsToDisplay` | `3` | 同时显示几位稀客；超出的用滚轮翻页。 |
| `[Display] MaxCombos` | `5` | 每位稀客显示几条完整套餐（1～5）；面板上的 `-` / `+` 可实时调。 |
| `[Display] ShowIngredients` | `true` | 是否在菜名后显示 `[主料: ...]`、`[加料: ...]`。 |
| `[Recommend] RequireIngredients` | `true` | 是否只推荐主料/加料库存足够的套餐。建议保持开启；关闭后可能推荐背包里没料的做法。 |
| `[Recommend] AllowNonPerfectFallback` | `true` | 没有 4 分组合时，是否显示最高分兜底及上限提示。 |
| `[Recommend] RecipePoolMode` | `Auto` | `Auto`：只用已解锁菜谱（读不到时退到今晚菜单）；`Tonight`：只用今晚菜单；`All`：所有菜谱（可能推荐未解锁菜，不推荐日常使用）。 |
| `[Cookware] Override` | 空 | 正常情况下插件会从营业场景自动读取真实厨具，**留空即可**。只有自动读取在你的环境一直失败时，才按文件内注释手填今晚厨具（如 `煮锅 = 2; 油锅 = 1`）作为兜底。 |
| `[Prices] CustomPrices` | 空 | 可选的自定义价格显示（`菜名 = 价格`，多项用分号）；留空即用游戏实际售价。 |

修改后保存，重新启动游戏进入营业生效。F8 设置面板里的改动除外，它会即时写回并把当前设置当场应用。

---

## 九、常见问题排查

### 9.1 启动后闪退 / 黑屏 / 完全进不去游戏

1. **先确认游戏本身完整**：Steam → 右键游戏 → 属性 → 已安装文件 → **验证游戏文件的完整性**，让它自动补回缺失文件，再启动一次。
2. 确认解压位置正确：游戏根目录里必须有 `winhttp.dll`、`doorstop_config.ini`、`.doorstop_version`、`dotnet\`、`BepInEx\`，并且它们和 `Touhou Mystia Izakaya.exe` 平级。
3. 查看 `<游戏根目录>\BepInEx\LogOutput.log` 的最后 50 行，看是否有 `Failed to load`、版本不匹配、`MissingMethodException`、`TypeLoadException` 等错误。
4. 如果你之前装过其他 Mod：移走所有其他插件（只保留稀客助手）再试一次，确认是否是 Mod 冲突。**不要**把本包里的 `winhttp.dll`、`dotnet`、`BepInEx\core`、`BepInEx\unity-libs` 覆盖到已有的其他 Mod 环境；已有 BepInEx 6 IL2CPP 的玩家请按第五节的“只取 1 个 DLL + 5 个 JSON”方式安装。
5. 还不行：把 `LogOutput.log` 和你的游戏版本号发到 Issues；如果能附上报错前后的操作更容易定位。不要公开发布个人存档。

> 说明：`winhttp.dll` 是 BepInEx 在 Windows 上加载游戏的方式，杀毒软件偶尔会误报。若被误隔离，需要从杀软隔离区恢复并把游戏目录加入信任；是否放行请自行确认来源和哈希。

### 9.2 能进游戏，但没有面板

按顺序检查：

1. **现在是不是营业场景？** 插件只在夜晚营业场景（含营业流程）记稀客和画面板；白天地图不显示面板（F10 仍可切换显隐状态）。
2. 按一次 **F10**，看是不是之前被隐藏了。
3. 营业中是否有稀客在场？没有稀客时不会凭空推荐；等稀客落座。
4. `BepInEx\LogOutput.log` 里搜索 `已挂载 SceneManager.OnGUI 绘制点` 和 `Mystia Guest Tag 已就绪`；缺任何一行说明插件没加载成功，回到四、五节检查目录。
5. 打开 `BepInEx\config\cc.mystia.guesttag.cfg`，确认 `Enabled = true`、`PanelOpacity` 不是 0、`FontSize` 不是过小。
6. 检查是否有两个 `GuestTag.dll`/`MystiaGuestTag.dll` 同时在 `plugins` 树里；移走旧的。

### 9.3 面板出现了，但一直显示“等待稀客点单”

- 稀客刚坐下、气泡还没点单时这是正常状态。等点单气泡出现，面板会切到推荐。
- 如果到了可以上菜时仍一直显示等待：查看 `LogOutput.log` 是否有 `本地数据`/`钩子` 的红色报错；确认你没有把游戏暂停在点单前；把日志附上来反馈。

### 9.4 为什么不是 4 分？为什么显示“上限3分/满意”？

- 只有材料齐全、厨具正确、酒水符合点单、加料后命中客人喜好等条件同时成立时，才可能达到 4 分。缺一样都会降到 3 分或更低。
- **不要替换加料**：插件推荐的加料有特定目标标签。例如把某道菜里的“黄油”换成“芝士”，可能让新增标签不再命中客人的点单条件或喜好，实际结算从 4 分掉到 3 分。
- **特殊任务菜**：气泡里的指定菜任务按游戏 NormalOrder 规则计分，通常上限就是 3 分；任务书委托菜会置顶，但同样可能因为点单/加料/酒水条件只到 3 分。面板会如实标出 `▶满意(上限3分)`，这并不是插件失效。
- **显示“无完美/最高X分”**：说明以你现在已解锁的菜谱、背包食材、厨具、酒水库存和预算，确实凑不出 4 分。可以补买食材/酒、换厨具或等第二天流行标签变化后再看。
- **流行趋势**：每天菜品/酒水有流行喜好与厌恶标签（客人喜好里会出现“流行·喜爱/流行·厌恶”）。插件会读取当天流行并重算；不要在跨天后继续照搬前一天的面板。
- **符卡**：面板上的 `▶完美·符卡` 是按当前数据算出的 4 分套餐；游戏实际是否触发奖励符卡还取决于该稀客有没有可用的符卡。你可以在 `BepInEx\config\MystiaGuestTag\serve_data.jsonl` 中查看实际上菜、结算评分与符卡检查记录来核对，而不是只看推荐文本。

### 9.5 看得到面板，但没看到推荐的 4 分菜

- 面板会优先显示当前稀客的**专属任务菜**；如果任务菜只有 3 分，第一行会标 `[⭐ 专属任务必点]` 和 `▶满意(上限3分)`，后面才列出普通 4 分完美套餐。
- 如果你没有解锁任何符合条件的菜谱，或背包里主料/加料不够，右上/标题里会提示缺失原因；先解锁/买齐材料。
- 检查 `BepInEx\config\cc.mystia.guesttag.cfg` 的 `[Cookware] Override` 是否被误填。正常情况下留空，让插件读取营业场景真实厨具；`煮锅 = 2; 油锅 = 1` 只应作为自动探测失败时的临时兜底。

### 9.6 上完菜面板不消失 / 一直显示旧推荐

- 先确认游戏是最新营业场景，且面板左下/右侧没有把“用餐中…”状态遮住；
- v4.0.0 已经根据上菜评价事件即时更新：上菜后该稀客会显示 `[用餐中...]`，如果还有其他在场稀客会自动让位一次；你手动滚回去看某位正在吃饭的客人时，不会被下一帧再次弹走；
- 若你看到卡死，按 F10 隐藏再显示可触发重画，把 `LogOutput.log` 和发生时间发到 Issues。

### 9.7 黑框控制台（终端窗口）

- 本安装包的 `BepInEx\config\BepInEx.cfg` 默认 `[Logging.Console] Enabled = false`，正常不会出现黑框。
- 若出现黑框（常见于你原本的 BepInEx 配置），**不要点右上角 ×**，部分配置下关闭它相当于退出游戏；先退出游戏，编辑 `BepInEx\config\BepInEx.cfg`：
  ```ini
  [Logging.Console]
  Enabled = false
  ```
  保存再启动即可。日志仍然会写入 `BepInEx\LogOutput.log`。

### 9.8 推荐/上菜记录在哪里？会不会上传？

- 启动日志：`<游戏根目录>\BepInEx\LogOutput.log`（**每次启动会重写**，只保留最近一次运行）；
- 推荐记录：`<游戏根目录>\BepInEx\config\MystiaGuestTag\recommend_data.jsonl`（追加写入，重启不会被清空）；
- 上菜/结算/符卡检查记录：`<游戏根目录>\BepInEx\config\MystiaGuestTag\serve_data.jsonl`（追加写入）；
- 以上都是本地纯文本 JSONL（每行一条 JSON）。想清理时在游戏关闭后删除 `MystiaGuestTag` 文件夹内的 `.jsonl` 即可，插件下次启动会自动重建。**不要只删 LogOutput.log 就说“没有日志”**，推荐和上菜记录在 JSONL 里。
- 插件不会因为写这些日志修改游戏存档；向作者反馈问题时附上 `LogOutput.log` 或相关 JSONL 片段即可，不需要提交游戏存档。

---

## 十、卸载与恢复

### 10.1 只卸载稀客助手（推荐）

1. 关闭游戏；
2. 删除/移走 `<游戏根目录>\BepInEx\plugins\GuestTag.dll`（以及旧版的 `BepInEx\plugins\MystiaGuestTag\MystiaGuestTag.dll` 或整个 `MystiaGuestTag` 子文件夹）；
3. 可选：删除 `<游戏根目录>\BepInEx\config\MystiaGuestTag\`（推荐与上菜日志）和 `cc.mystia.guesttag.cfg`（设置）、`cc.mystia.guesttag.specialguests.json`（导出数据）；
4. 启动游戏。如果插件曾经是你唯一的 Mod，BepInEx 运行时还会留在游戏目录但不会再加载助手；这不影响游戏正常启动。

### 10.2 彻底移除 BepInEx（仅在它是专为本插件安装时）

关闭游戏后，把下面这些**从游戏根目录**移走/删除（建议先备份）：

- `BepInEx\`
- `dotnet\`
- `winhttp.dll`
- `doorstop_config.ini`
- `.doorstop_version`

**警告：** 如果你还装了其他 BepInEx Mod，删除这些运行时会让其他 Mod 也一起失效；只卸载稀客助手的情况请按 10.1 做。删除后可以在 Steam 里“验证游戏文件完整性”确保原始游戏文件齐全。游戏存档不受这些文件影响。

### 10.3 出了问题怎么还原

- 全新安装：按 10.2 移走安装时放入的运行文件和 `BepInEx` 文件夹，再 Steam 验证完整性；
- 已有 BepInEx 环境：关闭游戏，把[第三节](#三安装前准备每一步都确认一下)备份的 `BepInEx` 文件夹覆盖回游戏根目录，再启动。

---

## 十一、兼容性与已知限制

- **只支持 Windows Steam 版 4.4.0e**（游戏更新后可能需要等待新版插件；不要在游戏更新后强行沿用旧 DLL）。
- 只对**稀客（特殊客人）**做推荐；普通客人不显示助手推荐。
- 面板给的是“按当前数据可达的组合”。做菜时请按推荐放对主料、加料、对应酒水与厨具；手动换料、漏料、换酒会改变实际得分。
- 专属任务/气泡任务、彩蛋、每日流行趋势、角色特殊结算会影响最终分数；插件如实显示可达分，不会伪造 4 分。
- 不会自动做菜、自动上菜、自动交任务、改存档或改游戏数值；它只做提示与本地记录。
- 游戏本体更新、其他 Mod 冲突、修改过的游戏文件、非官方平台版本不在保证范围内。

---

## 十二、源码与自行构建

源码仓库：<https://github.com/onlycareone/Mystia-Guest-Helper>  
源码包：Release 中的 `GuestTag-source-v4.0.0.zip`（与仓库 `src/MystiaGuestTag` 内容一致）。

自行构建需要：

- Windows 10/11 64 位；
- .NET SDK 8（用于构建 net6.0 目标，不会修改游戏本体）；
- 已安装并至少启动过一次的 **4.4.0e 游戏 + BepInEx 6（IL2CPP）**，以便 `BepInEx\core`、`BepInEx\interop` 的 DLL 存在（这些游戏本体文件**不随源码包/仓库分发**）。

在源码根目录执行：

```powershell
dotnet build .\src\MystiaGuestTag\MystiaGuestTag.csproj -c Release -p:GameDir="你的游戏根目录"
```

- `GameDir` 填含 `Touhou Mystia Izakaya.exe` 的那一层（不是 `BepInEx` 目录），也可以用环境变量 `TOUHOU_GAME_DIR` 传入；
- 构建产物在 `src\MystiaGuestTag\bin\Release\net6.0\MystiaGuestTag.dll`；
- 自己测试时把该 DLL 复制到 `<游戏根目录>\BepInEx\plugins\GuestTag.dll`（若你已有旧 DLL 请先移走旧版），并按第五节放入 `BepInEx\config` 下的数据 JSON；**不要**把编译输出的 `bin`、`obj` 或游戏 DLL 发到 Release 里。

---

## 十三、反馈问题时要带什么

请到 <https://github.com/onlycareone/Mystia-Guest-Helper/issues> 新建问题，并尽量附带：

1. 插件版本（本版 `v4.0.0`）和游戏版本（应为 `4.4.0e`）；
2. 发生了什么、期望是什么，以及如何复现（在哪个营业日、哪位稀客、面板显示了什么、你实际做了什么/上了什么菜）；
3. `<游戏根目录>\BepInEx\LogOutput.log`（最好保留发生问题那一次的完整文件）；
4. 如果与推荐/上菜有关，附上 `<游戏根目录>\BepInEx\config\MystiaGuestTag\recommend_data.jsonl` 和 `serve_data.jsonl` 中相关时间段的几行；
5. 如果面板不显示，说明 `BepInEx\plugins` 树中有哪些 DLL，以及有没有其他 Mod。

感谢你的测试与反馈，祝营业顺利。
