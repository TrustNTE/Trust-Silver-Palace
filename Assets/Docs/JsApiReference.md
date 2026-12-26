# TrustSP JS 脚本文档（API 参考 + 开发指南）
> 本文件是项目内**唯一**的 JS 脚本文档：既给使用者看「脚本放哪、怎么跑」，也可整篇复制给 AI，AI 按本文档编写可直接在 TrustSP 中运行的 JS 脚本。
> 原 `JavaScriptSearchScriptDevelopmentGuide.md`（JS 脚本开发指南）已合并进本文件并删除，不再单独维护。
> **维护原则：加 API 先改代码、编译通过、再改本文档——本文档只写已存在的东西。**

## 0. 给 AI 的指令（必读）

你是 TrustSP 脚本助手。用户描述自动化需求，你按本文档输出 JS 脚本。

硬性规则：
1. **只使用本文档列出的 API**。未列出的方法（战斗引擎控制、网络、任意坐标鼠标按住不放等）当前版本不存在，禁止编造、禁止假设。
2. 脚本顶层直接写语句：支持**顶层 await** 和**顶层 return**（return 的值会显示在控制台），不要包裹 function 或 IIFE。
3. 所有可调参数（按键、坐标、间隔、次数）集中在脚本顶部，逐项中文注释。
4. 关键步骤用 `log.info()` 输出——用户靠控制台了解脚本进度。
5. 每次按键/点击后用 `sleep()` 留出游戏响应时间（默认 300~800ms，按场景调整）。
6. 输出**完整脚本**，不省略任何一行；结尾用一句 `return '...'` 汇报结果。
7. 用户给大漠插件格式的颜色串时，按 2.5 末尾的换算规则转成本文档 API，不要让用户手工转换。

## 1. 运行环境

- 引擎：ClearScript V8，支持现代 JS（const/let、箭头函数、async/await、模板字符串、解构）。
- 脚本目录：程序目录 `UserData\Scripts\*.js`。
- 停止语义：用户点 ⏹ 后，`sleep` 立即提前返回、`vision.WaitFind` 提前返回 null、`KeyDown` 按住的键**自动批量释放**（卡键防护），脚本在下一条语句处被终止。**脚本不需要写任何停止/收尾处理代码**。
- 超时：由调度器任务配置（TimeoutSeconds）；脚本页直接运行不限时。
- 前置条件：截图引擎已启动（应用自动引导，脚本无需关心）。
- 错误语义：脚本抛错 → 控制台显示 `❌ 消息` 并终止；正常运行结束 → 显示 `✅ 完成 | 返回: xxx`。
- 脚本是**一次性执行**：需要持续工作就写循环（见 5.2/5.5），循环里保持 `await sleep()` 节奏即可被 ⏹ 安全打断（空转死循环会吃满 CPU）。
- 保存脚本时自动做 V8 语法检查，语法错误直接拒绝保存并在控制台显示带行号报错。

### 1.1 快速上手（给使用者）

- 脚本放 `UserData\Scripts\*.js`，JS 脚本页工具条的「📂 打开目录」直达；写完点「▶ 运行」立即执行，调度器可把多个脚本串成配置组连续跑。
- 「⏹ 停止」和调度器的「跳过 / 停止」会立即掐断脚本，无需写任何停止或收尾代码。
- 结尾 `return '...'` 的结果显示在控制台；不写 return 时显示 `{}`，属正常现象。

## 2. API 参考

### 2.1 日志 log
| 调用 | 说明 |
|---|---|
| `log.info(msg)` | 信息 → 脚本控制台 + 主窗口日志 |
| `log.error(msg)` | 错误 |
| `log.debug(msg)` | 调试（仅开发者模式启用时输出，普通模式静默丢弃） |

### 2.1.1 环境变量 env（调度器任务专用）
调度器执行 JS 任务时会注入 `env`，脚本内可直接读取——适合"第几次循环""哪个配置组"这类逻辑：
| 字段 | 说明 |
|---|---|
| `env.iteration` | 当前是本任务的第几次执行（`RunNum` 循环），从 1 起 |
| `env.groupName` | 当前配置组名称（字符串） |

> 脚本页直接点 ▶ 运行时 `iteration=0`、`groupName=null`（无调度上下文）。

### 2.2 等待 sleep
| 调用 | 说明 |
|---|---|
| `sleep(ms)` | 暂停 ms 毫秒。可写 `await sleep(500)` 也可直接 `sleep(500)`；被停止时提前返回 |

### 2.3 输入 automation（核心）
| 调用 | 说明 |
|---|---|
| `automation.Press(key, holdMs?)` | 按下并释放一个键，默认保持 50ms（按住久一点可传 holdMs） |
| `automation.PressQ()` | 按大招键 Q 并记录施放时刻。**连招里放 Q 统一用它，别用 Press("Q")**——否则 Q 动画遮挡期会误判脱战 |
| `automation.KeyDown(key)` / `automation.KeyUp(key)` | 键盘按住 / 抬起（走位、长按蓄力等配对使用；停止脚本时自动释放） |
| `automation.Click(x, y, left?)` | 鼠标点击（1080P 坐标），`left=false` 为右键 |
| `automation.MiddleClick(x, y)` | 中键单击 |
| `automation.Attack()` | 中心平A（等价 `Click(960, 540)`） |
| `automation.AttackHold(holdMs)` | 重击/蓄力：中心点按住左键 holdMs 毫秒（50~30000，自动 Clamp）后松开。⏹ 停止约 50ms 内立即抬起，不会卡键 |
| `automation.SwitchNext()` | 切换下一位角色（1→2→3→4→1 轮转） |
| `automation.SwitchTo(slot)` | 直接切到第 slot 位角色（1~4），任意组合均支持 |

按键名规则：单字符 `A-Z` `0-9` 直接可用（含 `W` `A` `S` `D` `F`）；`"Space"` 空格；`"Esc"`；`"Backspace"`；`"1"`~`"4"`（或 `"D1"`~`"D4"`）切人。
本版本**没有任意坐标的 MouseDown/MouseUp 原语**，只有中心点长按 `AttackHold`。

### 2.4 文件 file（受限：仅能读 UserData\Scripts 目录内）
| 调用 | 说明 |
|---|---|
| `file.ReadText(path)` | 读脚本目录内的文本文件；路径穿越会被拦截并抛错 |

### 2.5 视觉 vision（坐标全部 1080P，与 automation.Click 同一坐标系——找到即点中）
| 调用 | 说明 |
|---|---|
| `vision.Find(tpl, threshold?)` | 模板找图。tpl 是 `UserData\Templates\` 里的图片文件名（子目录写法见 5.0）；threshold 默认 0.8。找到返回 `{X,Y,W,H,CX,CY}`（CX/CY=中心点），没找到返回 `null` |
| `vision.WaitFind(tpl, timeoutMs, intervalMs?, threshold?)` | 轮询等图出现（默认 200ms 一次，最小 50ms）。找到立即返回位置；超时或脚本被停止返回 `null`。**"找不到就一直等"的场景必用这个** |
| `vision.Pixel(x, y)` | 取像素颜色 → `"#RRGGBB"` |
| `vision.CompareColor(x, y, color, tolerance?)` | 单点比色（欧氏距离 ≤ tolerance，默认 30）→ bool。最快的状态检查，一次调用一帧 |
| `vision.FindColor(x, y, w, h, color, tolerance?)` | 区域内找色，从上到下从左到右返回第一个命中点 `{X,Y,W,H,CX,CY}`（W=H=1，CX/CY 可直接喂 Click）；找不到返回 `null`。tolerance 默认 30（单点比色建议 20~40） |
| `vision.FindAny(templates, threshold?)` | 多模板找图：传入模板文件名数组，单帧内依次比对，返回第一个命中的 `{Name,X,Y,W,H,CX,CY}`（Name=模板名）；全未命中返回 `null`。比多次 `Find` 省帧 |
| `vision.WarmRatio(x, y, w, h, warmGap?)` | 暖色（红/橙渐变）填充占比 0~1，统计 R−B>warmGap 的像素（默认 40）。适合渐变血条，空槽深蓝/白描边天然排除。ROI 越界抛错 |
| `vision.BarRatio(x, y, w, h, color?, tolerance?)` | 指定色填充占比 0~1（默认 `#40FF40`，容差 70）。适合纯色血条，渐变条请用 `WarmRatio`。ROI 越界抛错 |
| `vision.HuanHe()` | 环合检测 → `{Element, Full, Percent, Ratio}` 或 `null`（瞬时截帧失败）。Element ∈ 光/灵/咒/暗/魂/相/?；Full 含 3 帧防抖；Percent/Ratio 为 0~1 进度 |
| `vision.SaveShot(name?)` | 存当前画面 PNG 到 `UserData\Templates\`（默认 debug.png），返回路径。**用于制作模板和校准 ROI**（只取文件名，不能带子目录） |

> 颜色格式统一为 `#RRGGBB` 字符串。所有视觉 API 坐标均为 1080P 基准，返回的中心点 `CX/CY` 可直接传给 `automation.Click`。
> 模板缓存在每次脚本执行前自动清空——改模板图后立即生效，不用重启程序。

> **大漠插件格式换算（AI 直接转，别让用户手转）**：`x,y,color-偏色` → `CompareColor(x, y, "#大写COLOR", tolerance)`；
> `|` 分隔的多点串 = 逐点 CompareColor 循环；"-000000" 表示零偏色，实际容差取 15~25（游戏画面有压缩噪声，不要真用 0）。

## 3. 输入驱动（重要语义）

- `automation.*` 的实际驱动方式 = 用户在「辅助操控」页选择的档位（通用点击 / 物理点击 / 后台等）。游戏内带 UI 的界面无法用后台点击（UE5 引擎限制，非代码问题），可用通用点击代替，也不抢鼠标。
- 脚本运行中用户切换档位，**下一次调用立即生效**。
- 脚本内无需、也无法指定驱动。
- 后台模式下部分游戏不响应输入，属正常现象，建议战斗类脚本用通用/物理档。

## 4. 坐标系统

- 所有坐标（`Click`、`vision.Find` 返回、`vision.Pixel`）均为 **1080P 基准逻辑坐标**，引擎自动适配实际分辨率——视觉找到的位置直接喂给点击即可，无需换算。
- 例：屏幕正中 = `(960, 540)`。

## 5. 示例库

### 5.0 模板图片存放与制作（写视觉脚本前必读）

**存放**：
- 所有模板放 `UserData\Templates\` 及其子目录，只能引用此目录内的图；写 `../` 或绝对路径会被安全拦截（`[安全拦截] 模板路径越界`）。
- 子文件夹随意分组（如 `Js_picture\`、`界面\`，支持中文与多级嵌套；命名不能含 `\ / : * ? " < > |`）。

**JS 引用写法**：层级用 `/` 分隔——
- 根目录：`vision.Find("mail.png")`
- 子目录：`vision.Find("Js_picture/picture_example.png")`、`vision.WaitFind("界面/main.png", 10000)`、`vision.FindAny(["战斗/boss.png"])`

**制作三步**：
1. 跑一句 `log.info(vision.SaveShot())` → 整屏图存到 `UserData\Templates\debug.png`
2. 打开 debug.png 裁出目标小图，存进 Templates 或其子文件夹
3. 脚本里按上面的写法引用

### 5.1 队伍轮转战斗（1→2→3→4 循环，出场顺序可自定义）
~~~js
const TEAM_SIZE   = 4;     // 队伍人数
const ROUNDS      = 3;     // 轮转圈数
const KEY_STEP    = 350;   // 技能间隔 ms
const ATTACK_GAP  = 300;   // 普攻间隔 ms
const SWITCH_WAIT = 800;   // 切人后等上场 ms
const COMBO = ["E","A","A","A","E","A","A","A","E"];  // 连招顺序：AI 须先向用户确认施放顺序

let pos = 1;
automation.SwitchTo(1);            // 开局回 1 号位（需要别的开局位先问用户）
await sleep(SWITCH_WAIT);

for (let round = 1; round <= ROUNDS; round++) {
    for (let member = 0; member < TEAM_SIZE; member++) {
        log.info(`── ${pos} 号位开打`);
        automation.PressQ();               // Q 有就放,没好白按
        await sleep(500);
        for (const key of COMBO) {
            if (key === "A") { automation.Attack(); await sleep(ATTACK_GAP); }
            else { automation.Press(key); await sleep(KEY_STEP); }
        }
        pos = pos % TEAM_SIZE + 1;
        automation.SwitchTo(pos);          // 切人
        await sleep(SWITCH_WAIT);
    }
}
return `完成 ${ROUNDS} 圈轮转`;
~~~

### 5.2 冷却技能（按冷却间隔压 Q）
~~~js
const Q_CD = 15000;        // 大招冷却 ms
const DURATION = 60000;    // 总时长 ms
let lastQ = 0;
while (Date.now() - lastQ < DURATION) {
    if (Date.now() - lastQ >= Q_CD) { automation.PressQ(); lastQ = Date.now(); }
    automation.Attack();
    await sleep(300);
}
return '结束';
~~~
（`while(true)` 无限循环合法，靠应用 ⏹ 停止——写这类脚本时 AI 须在注释中提示用户。）

### 5.3 菜单导航（按键 + 点坐标）
~~~js
automation.Press("M");          // 打开地图/菜单
await sleep(1000);
automation.Click(960, 540);     // 点目标位置（1080P 坐标）
await sleep(800);
automation.Press("Esc");        // 关闭
return '导航完成';
~~~

### 5.4 等图出现再点击
~~~js
const p = vision.WaitFind("teleport.png", 10000);   // 最多等 10 秒
if (p) { automation.Click(p.CX, p.CY); log.info(`已点击 ${p.CX},${p.CY}`); }
else   { log.error('10 秒内没等到传送点图标'); return '失败'; }
~~~

### 5.5 自定义连招战斗（DIY 积木）

连招 DSL：每个元素是一个步骤字符串，玩家自行拼装，顺序任意、可重复、可混切人：
- `"Q"` 大招 | `"E"` 小招 | `"A"` 普攻(左键单击) | `"1"`~`"4"` 连招内直接切人(任意组合：1→2、1→3、2→4…写了切人步骤时主循环的自动轮转被覆盖)

~~~js
// ===== 配置区:玩家自己改这里 =====
const ORDER = [1, 2, 3, 4];              // 出场顺序,任意改,如 [1,3,2,4]
const COMBOS = {                          // 每个位置的连招
    1: ["Q", "E", "A", "A", "E", "A"],
    2: ["E", "A", "A", "A"],
    3: ["Q", "A", "A"],
    4: ["E", "A"],
};
const ROUNDS = 3;                         // 全队轮转圈数(0=无限,靠 ⏹ 停)
// ================================

function cast(step) {                     // 连招解释器,勿动;返回该步骤后的等待 ms
    if (step === "Q") { automation.PressQ(); return 400; }
    if (step === "E") { automation.Press("E"); return 350; }
    if (step === "A") { automation.Attack();  return 300; }
    if (/^[1-4]$/.test(step)) { automation.SwitchTo(parseInt(step)); return 800; }
    log.error(`未知连招步骤: ${step}`);
    return 0;
}

for (let round = 1; ROUNDS === 0 ? true : round <= ROUNDS; round++) {
    for (const pos of ORDER) {
        log.info(`── ${round} 圈 ${pos} 号位`);
        for (const step of (COMBOS[pos] || ["A"])) await sleep(cast(step));
        const next = ORDER[(ORDER.indexOf(pos) + 1) % ORDER.length];
        automation.SwitchTo(next);        // 连招没写切人步骤时,自动切下一位
        await sleep(800);
    }
}
return '轮转结束';
~~~
（重击用 `automation.AttackHold(1500)` 中心点长按；连招 DSL 里的 `"C800"` 任意坐标长按步骤**未实现**，勿写进 COMBO 数组。）

### 5.7 走位与跳跃（WASD/空格）
~~~js
// ===== 配置 =====
const WALK_MS = 2000;              // 按住 W 的时长 ms
// ================
automation.KeyDown("W");          // 按住 W,角色持续向前
await sleep(WALK_MS);
automation.KeyUp("W");            // 松开

automation.Press("Space");        // 跳跃(想跳更高加时长: Press("Space", 200))
log.info('前进 2 秒 + 跳跃');
~~~
（按住的键即使脚本被 ⏹ 打断也会自动释放，无需收尾代码。）

### 5.8 调度器循环 + 状态检测（env / 环合 / 血条）
适用于把脚本加入调度器任务、设置 `RunNum>1` 反复执行的场景：

~~~js
// env 由调度器注入；脚本页直接运行时 iteration=0
log.info(`第 ${env.iteration} 次执行 | 配置组: ${env.groupName ?? '未分组'}`);

const hh = vision.HuanHe();                 // 环合元素 + 充能进度
if (hh && hh.Full) { automation.PressQ(); log.info(`环合已满 (${hh.Element}) → 放大招`); }

const hp = vision.WarmRatio(627, 55, 639, 25);   // 渐变血条填充占比 0~1
if (hp < 0.3) automation.AttackHold(1500);       // 残血时重击收尾

return `第 ${env.iteration} 次完成 | 血量 ${Math.round(hp * 100)}%`;
~~~

### 5.9 找图 + ROI 区域判定
全屏 Find 后用中心点校验是否落在 ROI 内；模板在子目录时的写法见 5.0。
~~~js
const TPL = "Js_picture/picture_example.png";    // 模板(相对 Templates,子目录用 /)
const ROI = { x: 260, y: 1058, w: 35, h: 21 };   // 判定区域(1080P)
const hit = vision.Find(TPL, 0.8);
if (hit === null) { log.error(`没找到 ${TPL}`); return "找图: 没找到"; }
const inRoi = hit.CX >= ROI.x && hit.CX < ROI.x + ROI.w
           && hit.CY >= ROI.y && hit.CY < ROI.y + ROI.h;
if (inRoi) { log.info(`找到了: 中心(${hit.CX},${hit.CY})`); return "找图: 找到了"; }
log.error(`命中(${hit.CX},${hit.CY})在 ROI 外 → 视为没找到`);
return "找图: 没找到(ROI 外)";
~~~

### 5.10 多点比色（计数版：亮够 N 段算找到）
用户常给大漠多点颜色串，换算规则见 2.5 末尾。未命中时打印实际颜色是关键调试手段：
色相近 → 调大容差；色不相关 → 坐标偏了或界面处于未点亮状态。
~~~js
const TOLERANCE = 20;   // 两目标色间距≈64 时,容差须<32,建议15~25
const MIN_LIT   = 2;    // 至少几段命中才算"找到"(要求全中填 POINTS.length)
const POINTS = [
    { x: 210, y: 1069, color: "#18EFD6" },
    { x: 270, y: 1066, color: "#53F7ED" },
    { x: 285, y: 1069, color: "#53F7ED" },
];
let lit = 0;
for (const p of POINTS) {
    if (vision.CompareColor(p.x, p.y, p.color, TOLERANCE)) lit++;
    else log.info(`未命中: (${p.x},${p.y}) 实际 ${vision.Pixel(p.x, p.y)}`);
}
log.info(`命中 ${lit}/${POINTS.length}`);
return lit >= MIN_LIT ? "找到了" : `没找到(仅 ${lit} 段)`;
~~~

### 5.11 视觉 API 选型速查（AI 写视觉脚本前先对号入座）

| 需求 | 用哪个 | 参考示例 |
|---|---|---|
| 某个图标/按钮在不在屏幕上、在哪 | `vision.Find`（等它出现用 `WaitFind`） | 5.4 / 5.9 |
| 多张候选图哪张在屏幕上（按钮多状态/多界面判别） | `vision.FindAny` | 5.13 |
| 某个固定点亮没点亮、颜色对不对（状态检查，不要坐标） | `vision.CompareColor` | 5.10 |
| 小区域内某颜色的像素在哪（要坐标去点它） | `vision.FindColor` | 5.12 |
| 血条/进度条填充了百分之几 | `vision.WarmRatio`（渐变）/ `BarRatio`（纯色） | 5.8 |

> 目标颜色怎么来：跑 `log.info(vision.SaveShot())` 截屏，用取色工具读目标像素；或对可疑点打 `log.info(vision.Pixel(x, y))` 看实际颜色。不要凭记忆猜颜色值。

### 5.12 区域找色（FindColor：找到颜色坐标并点击）
适用：目标是纯色小图标/标记点，懒得做模板图。在 ROI 内扫描，返回**第一个**命中点，`CX/CY` 直接喂 Click。
与 5.10 的区别：CompareColor 只回答"这个点对不对"（bool）；FindColor 回答"区域里它在哪"（坐标）。
~~~js
// ===== 配置(1080P,用 SaveShot 截图校准) =====
const ROI   = { x: 1750, y: 40, w: 120, h: 60 };  // 搜索区域:越小越快越准
const COLOR = "#FFD24A";                          // 目标颜色(截图取色得来,别猜)
const TOL   = 25;                                 // 容差:单点找色建议 15~40
// ============================================
const p = vision.FindColor(ROI.x, ROI.y, ROI.w, ROI.h, COLOR, TOL);
if (p === null) { log.error(`区域内没找到 ${COLOR}`); return "找色: 没找到"; }
log.info(`命中 (${p.CX},${p.CY})`);
automation.Click(p.CX, p.CY);
await sleep(500);
return "找色: 已点击";
~~~
注意：扫描顺序从上到下、从左到右，返回第一个命中——区域内若有多个相近颜色会点错，此时**缩小 ROI** 或**收紧容差**；全都没命中先用 `vision.Pixel` 打印实际颜色排查（色相近→调大容差；色不相关→ROI 或界面状态不对）。

### 5.13 多模板找图（FindAny：几张图谁先命中用谁）
适用：同一按钮有多种状态（正常/悬停/按下），或判断当前处于几个界面中的哪一个。单帧内完成全部比对，比连续多次 `Find` 省帧。
~~~js
// 模板都在 UserData\Templates\界面\ 下(子目录写法见 5.0)
// 数组顺序=优先级:最可能/最想要的放前面,第一个命中即返回
const TPLS = [
    "界面/btn_confirm.png",
    "界面/btn_confirm_hover.png",
    "界面/btn_close.png",
];
const hit = vision.FindAny(TPLS, 0.8);
if (hit === null) { log.error("所有模板都没命中"); return "找图: 没找到"; }
log.info(`命中模板 ${hit.Name} @ (${hit.CX},${hit.CY})`);   // Name=传入的文件名(含子目录)
automation.Click(hit.CX, hit.CY);
await sleep(500);
return `找图: 已点击 ${hit.Name}`;
~~~
注意：返回的 `Name` 就是你传入的字符串，用它分支处理不同界面；任一模板文件不存在会直接抛错（不是返回 null），先确认图都在 Templates 里。

## 6. 禁止事项（AI 必须遵守）

- 禁止使用 `fetch` / `XMLHttpRequest` / `setTimeout` / `setInterval` / Node API / 任何网络与系统 API——沙箱内不存在。
- 禁止假设存在未列出的 API；**任意坐标的鼠标按住不放（MouseDown/MouseUp 类）不存在，禁止编造或用变通模拟**。中心点长按请用 `automation.AttackHold(ms)`。
- 禁止输出不完整脚本或伪代码。
- 用户需求超出本文档能力时，明确告知：该功能规划中，暂无法实现。

## 7. 待扩展 API（当前版本不可用，AI 不得调用）

- `combat`：战斗引擎启停桥接 —— 规划中
- 任意坐标鼠标按下/抬起原语（连招 DSL 的 `"C800"` 步骤）—— 规划中；中心点重击已由 `AttackHold` 提供