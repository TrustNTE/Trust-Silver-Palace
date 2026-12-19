using System;
using System.Threading;
using System.Threading.Tasks;
using TrustSP.Helpers;

namespace TrustSP.Services.Interfaces
{
    public interface IInputRouter
    {
        /// <summary>
        /// 当前配置生效的驱动类型（用于日志展示）
        /// </summary>
        InputDriveType CurrentDrive { get; }

        // ===== 鼠标 =====
        // 坐标约定：本接口的点击方法默认接收 1080P 逻辑坐标，内部自动换算到窗口当前的实际分辨率，
        //           模块在 1080P 标准帧上识别到什么坐标，就原样传入，不需要自己做换算。
        //           只有方法名带 Client 的才接收窗口的真实像素坐标且不换算。

        /// <summary>
        /// 按配置驱动点击。传入 1080P 逻辑坐标，内部换算到窗口当前的实际分辨率。
        /// 返回实际点击的客户区坐标，供调用方打日志。
        /// </summary>
        (int Px, int Py) Click(IntPtr hwnd, int logicalX, int logicalY, bool isLeft = true);

        /// <summary>
        /// 按配置驱动点击（窗口真实客户区坐标，不换算）。
        /// 仅用于坐标系不是 1080P 基准的窗口，例如启动器——它的尺寸不归截图引擎记录，
        /// 传入的坐标必须已经是该窗口的真实像素位置。
        /// </summary>
        void ClickClient(IntPtr hwnd, int clientX, int clientY, bool isLeft = true);

        /// <summary>
        /// 与 <see cref="Click"/> 等价，保留给已有调用方。
        /// </summary>
        (int Px, int Py) ClickLogical(IntPtr hwnd, int logicalX, int logicalY, bool isLeft = true) => Click(hwnd, logicalX, logicalY, isLeft);

        /// <summary>
        /// 带执行结果的逻辑点击：返回 false 表示点击被安全守卫放弃（并未真正按下），
        /// 调用方据此避免把失败写成“已点击”并据此进入冷却。
        /// allowWhenUserBusy = true 时跳过“等待用户停手”，供自动剧情等已接管鼠标的场景使用。
        /// </summary>
        bool TryClickLogical(IntPtr hwnd, int logicalX, int logicalY, out int px, out int py, bool isLeft = true, bool allowWhenUserBusy = false);

        /// <summary>
        /// 带执行结果的真实客户区坐标点击（不换算），语义同 <see cref="TryClickLogical"/>。
        /// 物理点击 / 后台点击不走光标守卫，发出即返回 true；只有通用点击（Trick）可能返回 false。
        /// </summary>
        bool TryClickClient(IntPtr hwnd, int clientX, int clientY, bool isLeft = true, bool allowWhenUserBusy = false);

        /// <summary>
        /// 中键单击（战斗锁定目标）。传入 1080P 逻辑坐标。
        /// 返回实际点击的客户区坐标，供调用方打日志。
        /// </summary>
        (int Px, int Py) MiddleClick(IntPtr hwnd, int logicalX, int logicalY);

        /// <summary>
        /// 中键单击（窗口真实客户区坐标，不换算）。适用范围同 <see cref="ClickClient"/>。
        /// </summary>
        void MiddleClickClient(IntPtr hwnd, int clientX, int clientY);

        /// <summary>
        /// 与 <see cref="MiddleClick"/> 等价，保留给已有调用方。
        /// </summary>
        (int Px, int Py) MiddleClickLogical(IntPtr hwnd, int logicalX, int logicalY) => MiddleClick(hwnd, logicalX, logicalY);

        // ===== 鼠标按住（重击/蓄力场景，  v1.4）=====
        /// <summary>
        /// 按指定驱动按下鼠标键（不抬起）。1080P 逻辑坐标，内部归一化到当前视口。
        /// 驱动与坐标进入[卡键防护]台账；脚本停止/退出时由 ReleaseAllHeldKeys 兜底抬起。
        /// 与 <see cref="MouseUp"/> 配对使用。
        /// </summary>
        void MouseDownWith(InputDriveType drive, IntPtr hwnd, int logicalX, int logicalY, bool isLeft = true);

        /// <summary>
        /// 抬起鼠标键。[卡键防护] 自动使用 MouseDown 时刻记录的驱动与坐标；未按下时幂等返回。
        /// </summary>
        void MouseUp(IntPtr hwnd, bool isLeft = true);

        // ===== 键盘 =====
        /// <summary>按配置驱动按键（按下+保持+抬起，阻塞调用线程）。</summary>
        void KeyPress(IntPtr hwnd, int virtualKey, int holdMs = 50);

        /// <summary>按配置驱动按下（不阻塞），与 KeyUp 配对（钓鱼等持续按住场景）。</summary>
        void KeyDown(IntPtr hwnd, int virtualKey);

        /// <summary>抬起。[卡键防护] 实际使用 KeyDown 时刻记录的驱动。</summary>
        void KeyUp(IntPtr hwnd, int virtualKey);

        // ===== 强制指定驱动（测试页/特殊场景，无视配置）=====
        /// <summary>
        /// 强制指定驱动点击（1080P 逻辑坐标，内部换算到窗口当前的实际分辨率）。
        /// 返回实际点击的客户区坐标，供调用方打日志。
        /// </summary>
        (int Px, int Py) ClickWith(InputDriveType drive, IntPtr hwnd, int logicalX, int logicalY, bool isLeft = true);

        /// <summary>
        /// 强制指定驱动点击（窗口真实客户区坐标，不换算）。适用范围同 <see cref="ClickClient"/>。
        /// </summary>
        void ClickClientWith(InputDriveType drive, IntPtr hwnd, int clientX, int clientY, bool isLeft = true);

        /// <summary>
        /// 强制指定驱动中键单击（窗口真实客户区坐标，不换算）。适用范围同 <see cref="ClickClient"/>。
        /// </summary>
        void MiddleClickClientWith(InputDriveType drive, IntPtr hwnd, int clientX, int clientY);

        /// <summary>强制指定驱动中键单击（1080P 逻辑坐标）。返回实际点击的客户区坐标。</summary>
        (int Px, int Py) MiddleClickWith(InputDriveType drive, IntPtr hwnd, int logicalX, int logicalY);

        void KeyPressWith(InputDriveType drive, IntPtr hwnd, int virtualKey, int holdMs = 50);

        // 与上面同义的旧名称，保留给已有调用方
        void ClickLogicalWith(InputDriveType drive, IntPtr hwnd, int logicalX, int logicalY, bool isLeft = true) => ClickWith(drive, hwnd, logicalX, logicalY, isLeft);
        (int Px, int Py) MiddleClickLogicalWith(InputDriveType drive, IntPtr hwnd, int logicalX, int logicalY) => MiddleClickWith(drive, hwnd, logicalX, logicalY);

        // ===== 文本注入（WM_CHAR 直注，与驱动无关）=====
        Task InjectTextAsync(IntPtr hwnd, string text, int delayMs, CancellationToken ct);

        // ===== 停止/退出时的卡键释放 =====
        void ReleaseAllHeldKeys(IntPtr hwnd);
    }
}
