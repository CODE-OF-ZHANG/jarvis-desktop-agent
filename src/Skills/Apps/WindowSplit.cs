using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace DesktopAssistant
{
    internal enum SingleWindowAction
    {
        None = 0,
        Maximize = 1,
        Minimize = 2,
        Restore = 3,
        SnapLeft = 4,
        SnapRight = 5,
        SnapTop = 6,
        SnapBottom = 7,
        Center = 8,
        Grow = 9,
        Shrink = 10,
        ResizeExact = 11,
        MoveBy = 12,
        SnapTopLeft = 13,
        SnapTopRight = 14,
        SnapBottomLeft = 15,
        SnapBottomRight = 16,
        MoveExact = 17,
        MoveToNextScreen = 18,
        MoveToPrimaryScreen = 19
    }

    internal sealed class SingleWindowCommand
    {
        internal SingleWindowAction Action;
        internal string TargetApp;
        internal int Width;
        internal int Height;
        internal int DeltaX;
        internal int DeltaY;
        internal int TargetX;
        internal int TargetY;
    }

    internal sealed class SplitWindow
    {
        internal IntPtr Handle;
        internal int Pid, Dpi;
        internal long Created;
        internal string Process, ClassName, Title;
        internal bool Maximized, Minimized, Resizable;
        internal bool CanMaximize = true, CanMinimize = true;
        internal bool RestoreOnly;
        internal Rectangle Work, Bounds;
        internal Size Min;
        internal NativeSplit.Placement Placement;

        internal SplitWindow Copy() { return (SplitWindow)MemberwiseClone(); }

        internal SplitWindow At(Rectangle bounds)
        {
            var result = Copy();
            result.Maximized = false;
            result.Minimized = false;
            result.RestoreOnly = false;
            result.Bounds = bounds;
            result.Placement = new NativeSplit.Placement();
            return result;
        }

        internal SplitWindow AsMaximized()
        {
            var result = Copy();
            result.Maximized = true;
            result.Minimized = false;
            result.RestoreOnly = false;
            result.Bounds = result.Work;
            result.Placement = new NativeSplit.Placement();
            return result;
        }

        internal SplitWindow AsMinimized()
        {
            var result = Copy();
            result.Maximized = false;
            result.Minimized = true;
            result.RestoreOnly = false;
            result.Placement = new NativeSplit.Placement();
            return result;
        }

        internal SplitWindow AsRestored()
        {
            var result = Copy();
            result.Maximized = false;
            result.Minimized = false;
            result.RestoreOnly = true;
            if (result.Placement.Length != 0 &&
                result.Placement.Normal.Right > result.Placement.Normal.Left &&
                result.Placement.Normal.Bottom > result.Placement.Normal.Top)
            {
                result.Bounds = Rectangle.FromLTRB(
                    result.Placement.Normal.Left,
                    result.Placement.Normal.Top,
                    result.Placement.Normal.Right,
                    result.Placement.Normal.Bottom);
            }
            return result;
        }

        internal bool Unchanged(SplitWindow other)
        {
            return other != null && Handle == other.Handle && Process == other.Process && Created == other.Created &&
                Pid == other.Pid && ClassName == other.ClassName && Title == other.Title &&
                (Minimized || other.Minimized || Bounds == other.Bounds) &&
                Work == other.Work && Dpi == other.Dpi &&
                Maximized == other.Maximized && Minimized == other.Minimized &&
                other.Resizable == Resizable;
        }
    }

    internal sealed class WindowSplit
    {
        private readonly Func<HashSet<string>, bool, List<SplitWindow>> read;
        private readonly Func<SplitWindow, SplitWindow, bool> move;
        private readonly Func<List<Rectangle>> getAllWorkAreas;
        private readonly AppLauncher launcher;
        private readonly bool usesNativeWin32;
        private readonly object gate = new object();
        private SplitWindow[] original, current;
        private SplitWindow singleOriginal, singleCurrent;

        private const string Help = "支持左右分屏（如“把 VS Code 放左边，浏览器放右边”）、单窗调整与自由拖动（如“把微信最大化”“把微信还原”“把微信放右边”“把微信往左移 200 像素”“把微信拖到左上角”“把微信移到坐标 300 200”“把微信移到副屏”“把 QQ 居中”“把微信放大一点 / 缩小一点”“把 QQ 调成 1000x700”），以及“交换位置”或“撤销窗口调整”。";
        private const string Changed = "窗口已关闭、移动或身份变化，已停止。";
        private const string Missing = "没有可操作的上一次窗口调整，如需还原指定应用请直接说应用名（如“把微信还原”）。";
        private const string SwapIntent = @"^(?:交换|互换)(?:左右|两个)?(?:窗口|分屏)?位置$";
        private const string UndoIntent =
            @"^(?:请|帮我|麻烦)?\s*(?:(?:撤销|还原|恢复)(?:一下)?\s*(?:上一次|上次|刚才|刚刚)?(?:的)?(?:窗口)?(?:排列|分屏|布局|调整|大小|尺寸|原样|原状|原来(?:的)?(?:大小|尺寸)|正常(?:的)?(?:大小|尺寸)|默认(?:的)?(?:大小|尺寸))|(?:把|将)?\s*(?:刚才|刚刚|上一次|上次)?(?:的)?(?:主窗口|窗口)(?:大小|尺寸)?\s*(?:还原|恢复(?:原样|原状|原来(?:的)?(?:大小|尺寸)|正常(?:的)?(?:大小|尺寸)|默认(?:的)?(?:大小|尺寸))?)|(?:撤销|还原)(?:一下)?\s*(?:刚才|刚刚|上一次|上次)?(?:的)?(?:主窗口|窗口)|(?:取消|退出)(?:最大化|全屏显示|全屏))\s*(?:一下|回去|回来|吧)?$";

        private const string WindowNounOptional = @"(?:(?:的)?(?:主窗口|窗口)?(?:的)?(?:大小|尺寸)?)?";
        private const string RestoreTargetTail = @"(?:(?:成|为|到|回)\s*)?(?:原样|原状|原来(?:的)?(?:大小|尺寸|样子|窗口)?|原本(?:的)?(?:大小|尺寸)?|以前(?:的)?(?:大小|尺寸)?|之前(?:的)?(?:大小|尺寸)?|正常(?:的)?(?:大小|尺寸|窗口)?|默认(?:的)?(?:大小|尺寸|窗口)?|主窗口(?:大小|尺寸)?|窗口(?:大小|尺寸)?|大小|尺寸)";

        private static readonly Regex NonWindowNounRegex = new Regex(
            @"^(?:声音|音量|媒体音量|系统音量|外放|扬声器|麦克风|亮度|屏幕亮度|字体|字号|界面|文字|图片|网页|页面|专注|番茄钟|提醒|音乐|歌曲|视频|音频|播放|文件|数据|备份|密码|系统|电脑|网络|聊天|记录|回收站|设置|壁纸|主题|时钟|日历|天气|黄历|性能|倒数日|频谱|灵动岛|菜单栏|dock)(?:\s*组件)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleMaximizeBaRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:把|将)\s*(?<app>.+?)\s*" + WindowNounOptional + @"\s*(?:最大化|全屏显示|全屏)(?:\s*(?:一下|吧))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleMaximizePrefixRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:最大化|全屏显示)\s*(?:一下)?\s*(?<app>.+?)\s*" + WindowNounOptional + @"(?:\s*(?:一下|吧))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleMaximizeSuffixRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?<app>[\p{L}\p{N} ._+\-()（）#]{1,40}?)\s*" + WindowNounOptional + @"\s*(?:最大化|全屏显示|全屏)(?:\s*(?:一下|吧))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleMinimizeBaRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:把|将)\s*(?<app>.+?)\s*(?:(?:的)?(?:主窗口|窗口))?\s*最小化(?:\s*(?:一下|吧))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleMinimizePrefixRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*最小化\s*(?:一下)?\s*(?<app>.+?)(?:\s*(?:的)?(?:主窗口|窗口))?(?:\s*(?:一下|吧))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleMinimizeSuffixRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?<app>[\p{L}\p{N} ._+\-()（）#]{1,40}?)\s*(?:(?:的)?(?:主窗口|窗口))?\s*最小化(?:\s*(?:一下|吧))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleRestoreBaRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:把|将)\s*(?<app>.+?)\s*" + WindowNounOptional + @"\s*(?:(?:还原|恢复)(?:一下)?(?:" + RestoreTargetTail + @")?|(?:取消|退出)(?:最大化|全屏显示|全屏)|(?:变回|改回|调回)" + RestoreTargetTail + @")\s*(?:一下|回去|回来|吧)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleRestoreCancelMaxRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:取消|退出)\s*(?:一下)?\s*(?<app>.+?)\s*(?:的)?(?:主窗口|窗口)?(?:的)?(?:最大化|全屏显示|全屏)(?:\s*(?:状态|模式))?(?:\s*(?:一下|吧))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleRestorePrefixRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:还原|取消最大化|取消全屏|退出最大化|退出全屏|恢复)\s*(?:一下)?\s*(?<app>.+?)\s*(?:(?:的)?(?:主窗口|窗口)?(?:的)?(?:原来|原本|以前|之前|正常|默认)?(?:的)?(?:大小|尺寸)|(?:的)?(?:主窗口|窗口))?(?:\s*(?:一下|回去|回来|吧))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleRestoreSuffixRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?<app>[\p{L}\p{N} ._+\-()（）#]{1,40}?)\s*(?:(?<hasWin>(?:的)?(?:主窗口|窗口|大小|尺寸|窗口大小|窗口尺寸))\s*(?:(?:还原|恢复)(?:一下)?(?:" + RestoreTargetTail + @")?|(?:取消|退出)(?:最大化|全屏显示|全屏)|(?:变回|改回|调回)" + RestoreTargetTail + @")|(?:还原(?:一下)?(?:" + RestoreTargetTail + @")?|恢复(?:一下)?" + RestoreTargetTail + @"|(?:取消|退出)(?:最大化|全屏显示|全屏)|(?:变回|改回|调回)" + RestoreTargetTail + @"))\s*(?:一下|回去|回来|吧)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleSnapRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:(?:把|将)\s*)?(?<app>.+?)\s*(?:(?:的)?(?:主窗口|窗口))?\s*(?:拖动|拖拽|移动|移至|放|移|挪|靠|贴|拖|搬)(?:到|在|至)?\s*(?:屏幕)?(?<dir>左(?:半边|半屏|边|侧)?|右(?:半边|半屏|边|侧)?|上(?:半边|半屏|边|侧)?|下(?:半边|半屏|边|侧)?)(?:\s*(?:一下|吧))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleCornerRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:(?:把|将)\s*)?(?<app>.+?)\s*(?:(?:的)?(?:主窗口|窗口))?\s*(?:拖动|拖拽|移动|移至|放|移|挪|靠|贴|拖|搬)(?:到|在|至)?\s*(?:屏幕)?(?<corner>左上角?|右上角?|左下角?|右下角?)(?:\s*(?:一下|吧))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleMoveByRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:(?:把|将|拖动|移动|挪动)\s*)?(?<app>.+?)\s*(?:(?:的)?(?:主窗口|窗口))?\s*(?:往|向|朝)\s*(?<dir>左|右|上|下)(?:边|侧|面)?\s*(?:拖动|拖拽|移动|挪动|拉动|移|挪|拖|拉|靠)(?:\s*(?:一点点|一点儿|一点|一些|点|些|一下|(?<px>\d{2,4})\s*(?:px|像素)?))?(?:\s*(?:一下|吧))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleMoveExactRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:(?:把|将)\s*)?(?<app>.+?)\s*(?:(?:的)?(?:主窗口|窗口))?\s*(?:拖动|拖拽|移动|移至|放|移|挪|拖|搬)(?:到|至)?\s*(?:坐标|位置)?\s*(?:x\s*[:：=]?\s*)?(?<x>-?\d{1,4})\s*(?:,|，|\s+|y\s*[:：=]?\s*)\s*(?:y\s*[:：=]?\s*)?(?<y>-?\d{1,4})(?:\s*(?:px|像素))?(?:\s*吧)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleMonitorMoveRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:(?:把|将)\s*)?(?<app>.+?)\s*(?:(?:的)?(?:主窗口|窗口))?\s*(?:(?:拖动|拖拽|移动|移至|放|移|挪|拖|搬|切|切换)(?:到|至)?\s*(?<scr>副屏|另一个屏幕|另一块屏幕|下一块屏幕|下一个屏幕|扩展屏|主屏|主显示器|第一块屏幕)|换(?:个|一个)?屏幕)(?:\s*(?:一下|吧))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleCenterBaRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:(?:把|将)\s*)?(?<app>.+?)\s*(?:(?:的)?(?:主窗口|窗口))?\s*(?:(?:拖动|拖拽|移动|放|移|挪|拖)(?:到|在)?\s*(?:屏幕)?(?:正)?中间|居中(?:显示)?)(?:\s*(?:一下|吧))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleCenterPrefixRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*居中(?:显示)?\s*(?:一下)?\s*(?<app>.+?)(?:\s*(?:的)?(?:主窗口|窗口))?(?:\s*(?:一下|吧))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleScaleBaRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:(?:把|将)\s*)?(?<app>.+?)\s*" + WindowNounOptional + @"\s*(?<op>放大|调大|变大|拉大|缩小|调小|变小)(?:一点点|一点儿|一点|一些|点|些|一下)?(?:\s*吧)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleScalePrefixRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?<op>放大|调大|缩小|调小)\s*(?:一下)?\s*(?<app>.+?)\s*(?:的)?(?:主窗口|窗口)(?:大小|尺寸)?(?:一点点|一点儿|一点|一些|点|些|一下)?(?:\s*吧)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SingleResizeExactRegex = new Regex(
            @"^(?:请|帮我|麻烦)?\s*(?:(?:把|将|调整|设置)\s*)?(?<app>.+?)\s*" + WindowNounOptional + @"\s*(?:调成|调整成|调整为|调到|改成|设为|设置成|设置为|调大小到|大小为)\s*(?<w>\d{3,4})\s*(?:x|X|×|\*|乘以|乘|,|，|\s)\s*(?<h>\d{3,4})(?:\s*(?:px|像素))?(?:\s*吧)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        internal WindowSplit()
            : this((AppLauncher)null)
        {
        }

        internal WindowSplit(AppLauncher appLauncher)
        {
            read = NativeSplit.Read;
            move = NativeSplit.Move;
            getAllWorkAreas = NativeSplit.GetAllSafeWorkingAreas;
            launcher = appLauncher;
            usesNativeWin32 = true;
        }

        internal WindowSplit(Func<HashSet<string>, List<SplitWindow>> readWindows, Func<SplitWindow, SplitWindow, bool> moveWindow)
            : this(delegate (HashSet<string> apps, bool includeMin) { return readWindows(apps); }, moveWindow, null, null)
        {
        }

        internal WindowSplit(
            Func<HashSet<string>, bool, List<SplitWindow>> readWindows,
            Func<SplitWindow, SplitWindow, bool> moveWindow,
            AppLauncher appLauncher)
            : this(readWindows, moveWindow, appLauncher, null)
        {
        }

        internal WindowSplit(
            Func<HashSet<string>, bool, List<SplitWindow>> readWindows,
            Func<SplitWindow, SplitWindow, bool> moveWindow,
            AppLauncher appLauncher,
            Func<List<Rectangle>> allWorkAreasProvider)
        {
            read = readWindows;
            move = moveWindow;
            getAllWorkAreas = allWorkAreasProvider;
            launcher = appLauncher;
            usesNativeWin32 = false;
        }

        internal static bool IsCommand(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return false;
            string t = text.Trim().TrimEnd('。', '！', '!', '？', '?').Trim();
            if (t.Length == 0 || t.Length > 120) return false;

            if (Regex.IsMatch(t, SwapIntent) || Regex.IsMatch(t, UndoIntent)) return true;
            if (Regex.IsMatch(t, @"^(?:请|帮我)?(?:分屏|左右分屏|窗口管理帮助)")) return true;
            string a, b;
            if (Parse(t, out a, out b)) return true;
            SingleWindowCommand single;
            if (TryParseSingleCommand(t, out single)) return true;
            return false;
        }

        internal static bool Parse(string text, out string a, out string b)
        {
            Match m = Regex.Match(text, @"^(?:请|帮我)?(?:把|将)?\s*(.+?)\s*(?:放|移|靠)(?:到|在)?左(?:半边|半屏|边|侧)?\s*(?:[，,、]|和|然后|，再把)\s*(?:把|将)?\s*(.+?)\s*(?:放|移|靠)(?:到|在)?右(?:半边|半屏|边|侧)?$");
            if (!m.Success) m = Regex.Match(text, @"^(?:请|帮我)?(?:左右)?分屏\s*(.+?)\s*(?:[，,、]|和)\s*(.+?)$");
            a = m.Groups[1].Value.Trim(); b = m.Groups[2].Value.Trim();
            return m.Success;
        }

        internal static bool TryParseSingleCommand(string text, out SingleWindowCommand cmd)
        {
            cmd = null;
            if (String.IsNullOrWhiteSpace(text)) return false;
            string t = text.Trim().TrimEnd('。', '！', '!', '？', '?').Trim();
            if (t.Length == 0 || t.Length > 100) return false;

            // 双窗分屏优先，绝不误拆为单窗指令
            string splitA, splitB;
            if (Parse(t, out splitA, out splitB)) return false;

            // 1. 精确尺寸调整
            Match mExact = SingleResizeExactRegex.Match(t);
            if (mExact.Success)
            {
                string app = CleanAppTarget(mExact.Groups["app"].Value);
                int w, h;
                if (IsValidSingleTargetPhrase(app) &&
                    Int32.TryParse(mExact.Groups["w"].Value, out w) &&
                    Int32.TryParse(mExact.Groups["h"].Value, out h))
                {
                    cmd = new SingleWindowCommand { Action = SingleWindowAction.ResizeExact, TargetApp = app, Width = w, Height = h };
                    return true;
                }
                return false;
            }

            // 2. 还原 / 取消最大化 / 退出全屏（必须在最大化之前匹配，避免「把微信取消最大化」「取消微信最大化」「把微信退出全屏」被误识别为最大化）
            Match m = SingleRestoreBaRegex.Match(t);
            if (!m.Success) m = SingleRestoreCancelMaxRegex.Match(t);
            if (!m.Success)
            {
                Match mr = SingleRestorePrefixRegex.Match(t);
                if (mr.Success)
                {
                    bool isPlainRestoreVerb = Regex.IsMatch(t, @"^(?:请|帮我|麻烦)?\s*恢复");
                    // 「恢复 <X>」若不含窗口/大小/尺寸/原样/原来/默认/正常词，防止抢占「恢复专注」「恢复播放」「恢复干练管家」
                    if (!isPlainRestoreVerb || Regex.IsMatch(t, @"窗口|大小|尺寸|原样|原状|原来|原本|正常|默认"))
                        m = mr;
                }
            }
            if (!m.Success) m = SingleRestoreSuffixRegex.Match(t);
            if (m.Success)
            {
                string app = CleanAppTarget(m.Groups["app"].Value);
                if (IsValidSingleTargetPhrase(app))
                {
                    cmd = new SingleWindowCommand { Action = SingleWindowAction.Restore, TargetApp = app };
                    return true;
                }
                return false;
            }

            // 3. 最大化
            m = SingleMaximizeBaRegex.Match(t);
            if (!m.Success) m = SingleMaximizePrefixRegex.Match(t);
            if (!m.Success) m = SingleMaximizeSuffixRegex.Match(t);
            if (m.Success)
            {
                string app = CleanAppTarget(m.Groups["app"].Value);
                if (IsValidSingleTargetPhrase(app) &&
                    app.IndexOf("取消", StringComparison.Ordinal) < 0 &&
                    app.IndexOf("退出", StringComparison.Ordinal) < 0)
                {
                    cmd = new SingleWindowCommand { Action = SingleWindowAction.Maximize, TargetApp = app };
                    return true;
                }
                return false;
            }

            // 4. 最小化
            m = SingleMinimizeBaRegex.Match(t);
            if (!m.Success) m = SingleMinimizePrefixRegex.Match(t);
            if (!m.Success) m = SingleMinimizeSuffixRegex.Match(t);
            if (m.Success)
            {
                string app = CleanAppTarget(m.Groups["app"].Value);
                if (IsValidSingleTargetPhrase(app))
                {
                    cmd = new SingleWindowCommand { Action = SingleWindowAction.Minimize, TargetApp = app };
                    return true;
                }
                return false;
            }

            // 5. 居中 / 移到屏幕中间
            m = SingleCenterBaRegex.Match(t);
            if (!m.Success) m = SingleCenterPrefixRegex.Match(t);
            if (m.Success)
            {
                string app = CleanAppTarget(m.Groups["app"].Value);
                if (IsValidSingleTargetPhrase(app))
                {
                    cmd = new SingleWindowCommand { Action = SingleWindowAction.Center, TargetApp = app };
                    return true;
                }
                return false;
            }

            // 5b. 跨显示器移动（副屏 / 主屏 / 另一个屏幕）
            m = SingleMonitorMoveRegex.Match(t);
            if (m.Success)
            {
                string app = CleanAppTarget(m.Groups["app"].Value);
                if (IsValidSingleTargetPhrase(app))
                {
                    string scr = m.Groups["scr"].Value ?? "";
                    bool primary = scr.Contains("主") || scr.Contains("第一");
                    cmd = new SingleWindowCommand
                    {
                        Action = primary ? SingleWindowAction.MoveToPrimaryScreen : SingleWindowAction.MoveToNextScreen,
                        TargetApp = app
                    };
                    return true;
                }
                return false;
            }

            // 5c. 精确坐标拖动（移到 200, 100 / 移到坐标 300 200）
            m = SingleMoveExactRegex.Match(t);
            if (m.Success)
            {
                string app = CleanAppTarget(m.Groups["app"].Value);
                int tx, ty;
                if (IsValidSingleTargetPhrase(app) &&
                    Int32.TryParse(m.Groups["x"].Value, out tx) &&
                    Int32.TryParse(m.Groups["y"].Value, out ty))
                {
                    cmd = new SingleWindowCommand
                    {
                        Action = SingleWindowAction.MoveExact,
                        TargetApp = app,
                        TargetX = tx,
                        TargetY = ty
                    };
                    return true;
                }
                return false;
            }

            // 5d. 四角拖动/放置（左上角 / 右上角 / 左下角 / 右下角，须置于四边贴边之前）
            m = SingleCornerRegex.Match(t);
            if (m.Success)
            {
                string app = CleanAppTarget(m.Groups["app"].Value);
                string corner = m.Groups["corner"].Value;
                if (IsValidSingleTargetPhrase(app))
                {
                    SingleWindowAction act = SingleWindowAction.None;
                    if (corner.StartsWith("左上", StringComparison.Ordinal)) act = SingleWindowAction.SnapTopLeft;
                    else if (corner.StartsWith("右上", StringComparison.Ordinal)) act = SingleWindowAction.SnapTopRight;
                    else if (corner.StartsWith("左下", StringComparison.Ordinal)) act = SingleWindowAction.SnapBottomLeft;
                    else if (corner.StartsWith("右下", StringComparison.Ordinal)) act = SingleWindowAction.SnapBottomRight;
                    if (act != SingleWindowAction.None)
                    {
                        cmd = new SingleWindowCommand { Action = act, TargetApp = app };
                        return true;
                    }
                }
                return false;
            }

            // 5e. 相对方向拖动/平移（往左移一点 / 往右拖 200 像素 / 往上挪 100）
            m = SingleMoveByRegex.Match(t);
            if (m.Success)
            {
                string app = CleanAppTarget(m.Groups["app"].Value);
                string dir = m.Groups["dir"].Value;
                if (IsValidSingleTargetPhrase(app))
                {
                    int step = 0;
                    if (m.Groups["px"].Success) Int32.TryParse(m.Groups["px"].Value, out step);
                    int dx = 0, dy = 0;
                    if (dir == "左") dx = -(step > 0 ? Math.Max(20, Math.Min(2000, step)) : 160);
                    else if (dir == "右") dx = (step > 0 ? Math.Max(20, Math.Min(2000, step)) : 160);
                    else if (dir == "上") dy = -(step > 0 ? Math.Max(20, Math.Min(2000, step)) : 120);
                    else if (dir == "下") dy = (step > 0 ? Math.Max(20, Math.Min(2000, step)) : 120);
                    if (dx != 0 || dy != 0)
                    {
                        cmd = new SingleWindowCommand
                        {
                            Action = SingleWindowAction.MoveBy,
                            TargetApp = app,
                            DeltaX = dx,
                            DeltaY = dy
                        };
                        return true;
                    }
                }
                return false;
            }

            // 6. 单窗贴边（左/右/上/下半屏）
            m = SingleSnapRegex.Match(t);
            if (m.Success)
            {
                string app = CleanAppTarget(m.Groups["app"].Value);
                string dir = m.Groups["dir"].Value;
                if (IsValidSingleTargetPhrase(app))
                {
                    SingleWindowAction act = SingleWindowAction.None;
                    if (dir.StartsWith("左", StringComparison.Ordinal)) act = SingleWindowAction.SnapLeft;
                    else if (dir.StartsWith("右", StringComparison.Ordinal)) act = SingleWindowAction.SnapRight;
                    else if (dir.StartsWith("上", StringComparison.Ordinal)) act = SingleWindowAction.SnapTop;
                    else if (dir.StartsWith("下", StringComparison.Ordinal)) act = SingleWindowAction.SnapBottom;
                    if (act != SingleWindowAction.None)
                    {
                        cmd = new SingleWindowCommand { Action = act, TargetApp = app };
                        return true;
                    }
                }
                return false;
            }

            // 7. 相对放大 / 缩小
            m = SingleScaleBaRegex.Match(t);
            if (!m.Success) m = SingleScalePrefixRegex.Match(t);
            if (m.Success)
            {
                string app = CleanAppTarget(m.Groups["app"].Value);
                string op = m.Groups["op"].Value;
                if (IsValidSingleTargetPhrase(app))
                {
                    bool grow = op.Contains("大");
                    cmd = new SingleWindowCommand
                    {
                        Action = grow ? SingleWindowAction.Grow : SingleWindowAction.Shrink,
                        TargetApp = app
                    };
                    return true;
                }
                return false;
            }

            return false;
        }

        private static string CleanAppTarget(string raw)
        {
            string s = (raw ?? "").Trim().Trim('「', '」', '"', '\'', '“', '”', ' ');
            s = Regex.Replace(s, @"(?:的)?(?:原来|原本|以前|之前|默认|正常)?(?:的)?(?:大小|尺寸|界面|画面)$", "").Trim();
            s = Regex.Replace(s, @"(?:的)?(?:主窗口|窗口|软件|应用)$", "").Trim();
            s = Regex.Replace(s, @"的$", "").Trim();
            return s;
        }

        private static bool IsValidSingleTargetPhrase(string app)
        {
            if (String.IsNullOrWhiteSpace(app) || app.Length > 64) return false;
            if (NonWindowNounRegex.IsMatch(app)) return false;
            if (app.IndexOf('，') >= 0 || app.IndexOf(',') >= 0 ||
                app.IndexOf("然后", StringComparison.Ordinal) >= 0 ||
                app.IndexOf("并且", StringComparison.Ordinal) >= 0 ||
                app.IndexOf("放左", StringComparison.Ordinal) >= 0 ||
                app.IndexOf("放右", StringComparison.Ordinal) >= 0 ||
                app.IndexOf("播放", StringComparison.Ordinal) >= 0 ||
                app.IndexOf("管家", StringComparison.Ordinal) >= 0 ||
                app.IndexOf("语气", StringComparison.Ordinal) >= 0 ||
                app.IndexOf("人设", StringComparison.Ordinal) >= 0 ||
                app.IndexOf("静音", StringComparison.Ordinal) >= 0)
            {
                return false;
            }
            return true;
        }

        internal string Route(string text)
        {
            string t = (text ?? "").Trim().TrimEnd('。', '！', '!', '？', '?').Trim();
            if (Regex.IsMatch(t, UndoIntent)) return Undo() ?? "已还原上一次窗口位置与大小。";
            if (Regex.IsMatch(t, SwapIntent)) return Swap() ?? "已交换两个窗口的位置。";
            string a, b;
            if (Parse(t, out a, out b)) return Arrange(a, b, false) ?? "已左右分屏。";
            SingleWindowCommand single;
            if (TryParseSingleCommand(t, out single)) return AdjustSingle(single);
            return Help;
        }

        internal static bool Allowed(string name)
        {
            return !String.IsNullOrWhiteSpace(name) && !AssistantPaths.RestrictedName(name) &&
                Regex.IsMatch(name, @"^[\p{L}\p{N} ._+\-()（）]{1,64}(?:#\d{1,12})?$") &&
                !Regex.IsMatch(name, @"^(?:explorer|dwm|csrss|lsass|winlogon|shellexperiencehost|applicationframehost|searchhost|textinputhost|startmenuexperiencehost|taskmgr|system|desktopassistant|freefall|桌面|任务栏|资源管理器|系统资源管理器|文件资源管理器|任务管理器|贾维斯|助手|jarvis)(?:\.exe)?(?:#\d+)?$", RegexOptions.IgnoreCase);
        }

        private HashSet<string> Targets(string app)
        {
            string baseName = Regex.Replace(app.Split('#')[0], @"\.exe$", "", RegexOptions.IgnoreCase).Trim();
            string norm = baseName.ToLowerInvariant().Replace(" ", "");
            string[] names = null;
            switch (norm)
            {
                case "vscode": case "visualstudiocode": names = new[] { "Code" }; break;
                case "浏览器": names = new[] { "chrome", "msedge", "firefox", "brave", "opera" }; break;
                case "chrome": case "谷歌浏览器": case "googlechrome": names = new[] { "chrome" }; break;
                case "edge": case "微软浏览器": case "microsoftedge": names = new[] { "msedge" }; break;
                case "记事本": names = new[] { "notepad" }; break;
                case "画图": names = new[] { "mspaint" }; break;
                case "微信": case "wechat": case "weixin":
                case "qq": case "腾讯qq": case "扣扣": case "qqnt":
                case "tim": case "企业微信": case "腾讯会议": case "飞书": case "钉钉":
                case "qq音乐": case "qqmusic": case "腾讯音乐": case "网易云音乐": case "cloudmusic":
                    names = WindowActivator.ResolveSingleInstanceProcessNames(baseName);
                    break;
            }

            if (names == null || names.Length == 0)
            {
                AppCloseRequest resolved = AppCloser.ResolveRequest(baseName, AppCloseTier.GentleCloseWindow, baseName, launcher);
                if (resolved != null && !resolved.IsProtected && resolved.WhitelistMatched &&
                    resolved.ProcessNames != null && resolved.ProcessNames.Length > 0)
                {
                    names = resolved.ProcessNames;
                }
            }

            if (names == null || names.Length == 0)
                names = new[] { baseName };

            return new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        }

        private string Select(string app, List<SplitWindow> all, bool requireResizable, out SplitWindow target)
        {
            var names = Targets(app);
            var select = app.Split('#');
            var matches = all.Where(w =>
                names.Contains(w.Process) &&
                Allowed(w.Process) &&
                (!requireResizable || w.Resizable) &&
                (select.Length == 1 || w.Handle.ToInt64().ToString() == select[1])).ToList();

            target = matches.Count == 1 ? matches[0] : null;
            if (matches.Count == 0)
            {
                if (usesNativeWin32 && WindowActivator.IsAnyProcessRunning(names.ToArray()))
                    return "「" + app + "」当前没有可见窗口（可能已收起在托盘），请先打开它再调整窗口。";
                return "未找到可调整的普通窗口“" + app + "”。";
            }
            if (matches.Count > 1)
            {
                return "找到多个窗口，请用以下名称重新指定：\r\n" +
                    String.Join("\r\n", matches.Take(10).Select(w => app + "#" + w.Handle.ToInt64() + "  " + w.Title));
            }
            return null;
        }

        internal string AdjustSingle(SingleWindowCommand cmd)
        {
            if (cmd == null || cmd.Action == SingleWindowAction.None) return Help;

            lock (gate)
            {
                if (!Allowed(cmd.TargetApp))
                    return "拒绝调整受保护或未明确指定的窗口。";

                var targets = Targets(cmd.TargetApp);
                if (targets.Any(t => !Allowed(t)))
                    return "拒绝调整受保护或未明确指定的窗口。";

                bool includeMinimized = cmd.Action != SingleWindowAction.Minimize &&
                                        cmd.Action != SingleWindowAction.Grow &&
                                        cmd.Action != SingleWindowAction.Shrink;
                bool requireResizable = cmd.Action == SingleWindowAction.SnapLeft ||
                                        cmd.Action == SingleWindowAction.SnapRight ||
                                        cmd.Action == SingleWindowAction.SnapTop ||
                                        cmd.Action == SingleWindowAction.SnapBottom ||
                                        cmd.Action == SingleWindowAction.Grow ||
                                        cmd.Action == SingleWindowAction.Shrink ||
                                        cmd.Action == SingleWindowAction.ResizeExact;

                var all = read(targets, includeMinimized);
                SplitWindow win;
                string problem = Select(cmd.TargetApp, all, requireResizable, out win);
                if (problem != null) return problem;

                SplitWindow desired;
                string successText;
                List<Rectangle> allWorks = getAllWorkAreas != null ? getAllWorkAreas() : null;
                string planErr = BuildSingleTarget(win, cmd, singleOriginal, allWorks, out desired, out successText);
                if (planErr != null) return planErr;

                string applyErr = ApplySingle(win, desired, cmd.Action);
                if (applyErr != null) return applyErr;

                original = current = null;
                singleOriginal = win;
                return successText;
            }
        }

        private static string BuildSingleTarget(SplitWindow win, SingleWindowCommand cmd, SplitWindow previousOriginal, List<Rectangle> allWorkAreas, out SplitWindow desired, out string successText)
        {
            desired = null;
            successText = "";
            Rectangle work = win.Work;
            int minW = Math.Max(240, win.Min.Width);
            int minH = Math.Max(180, win.Min.Height);

            switch (cmd.Action)
            {
                case SingleWindowAction.Maximize:
                    if (!win.CanMaximize) return "窗口“" + cmd.TargetApp + "”不支持最大化。";
                    if (win.Maximized && !win.Minimized) return cmd.TargetApp + " 已经是最大化状态。";
                    desired = win.AsMaximized();
                    successText = "已将 " + cmd.TargetApp + " 最大化。";
                    return null;

                case SingleWindowAction.Minimize:
                    if (!win.CanMinimize) return "窗口“" + cmd.TargetApp + "”不支持最小化。";
                    if (win.Minimized) return cmd.TargetApp + " 已经是最小化状态。";
                    desired = win.AsMinimized();
                    successText = "已将 " + cmd.TargetApp + " 最小化。";
                    return null;

                case SingleWindowAction.Restore:
                    if (win.Maximized || win.Minimized)
                    {
                        desired = win.AsRestored();
                        successText = "已还原 " + cmd.TargetApp + " 窗口大小。";
                        return null;
                    }
                    if (previousOriginal != null &&
                        previousOriginal.Handle == win.Handle &&
                        previousOriginal.Pid == win.Pid &&
                        previousOriginal.Created == win.Created &&
                        !previousOriginal.Maximized &&
                        !previousOriginal.Minimized &&
                        previousOriginal.Bounds != win.Bounds)
                    {
                        desired = win.At(previousOriginal.Bounds);
                        successText = "已还原 " + cmd.TargetApp + " 窗口位置与大小。";
                        return null;
                    }
                    return cmd.TargetApp + " 当前已是正常窗口大小。";

                case SingleWindowAction.SnapLeft:
                {
                    int half = work.Width / 2;
                    if (minW > half || minH > work.Height) return "目标工作区小于窗口的最小尺寸。";
                    desired = win.At(new Rectangle(work.Left, work.Top, half, work.Height));
                    successText = "已将 " + cmd.TargetApp + " 放到左半屏。";
                    return null;
                }

                case SingleWindowAction.SnapRight:
                {
                    int half = work.Width / 2;
                    int rightW = work.Width - half;
                    if (minW > rightW || minH > work.Height) return "目标工作区小于窗口的最小尺寸。";
                    desired = win.At(new Rectangle(work.Left + half, work.Top, rightW, work.Height));
                    successText = "已将 " + cmd.TargetApp + " 放到右半屏。";
                    return null;
                }

                case SingleWindowAction.SnapTop:
                {
                    int halfH = work.Height / 2;
                    if (minW > work.Width || minH > halfH) return "目标工作区小于窗口的最小尺寸。";
                    desired = win.At(new Rectangle(work.Left, work.Top, work.Width, halfH));
                    successText = "已将 " + cmd.TargetApp + " 放到上半屏。";
                    return null;
                }

                case SingleWindowAction.SnapBottom:
                {
                    int halfH = work.Height / 2;
                    int botH = work.Height - halfH;
                    if (minW > work.Width || minH > botH) return "目标工作区小于窗口的最小尺寸。";
                    desired = win.At(new Rectangle(work.Left, work.Top + halfH, work.Width, botH));
                    successText = "已将 " + cmd.TargetApp + " 放到下半屏。";
                    return null;
                }

                case SingleWindowAction.Center:
                {
                    Rectangle baseRect = GetEffectiveNormalBounds(win, work);
                    int w = Math.Max(minW, Math.Min(work.Width, baseRect.Width));
                    int h = Math.Max(minH, Math.Min(work.Height, baseRect.Height));
                    int x = work.Left + (work.Width - w) / 2;
                    int y = work.Top + (work.Height - h) / 2;
                    desired = win.At(new Rectangle(x, y, w, h));
                    successText = "已将 " + cmd.TargetApp + " 居中显示。";
                    return null;
                }

                case SingleWindowAction.Grow:
                {
                    if (win.Maximized && !win.Minimized) return cmd.TargetApp + " 当前已是最大化，无法继续放大。";
                    Rectangle cur = GetEffectiveNormalBounds(win, work);
                    int newW = Math.Min(work.Width, Math.Max(cur.Width + 120, (int)Math.Round(cur.Width * 1.20)));
                    int newH = Math.Min(work.Height, Math.Max(cur.Height + 90, (int)Math.Round(cur.Height * 1.20)));
                    if (newW <= cur.Width && newH <= cur.Height)
                        return cmd.TargetApp + " 已接近当前屏幕工作区上限。";
                    desired = win.At(ClampCenteredRect(work, cur, newW, newH));
                    successText = String.Format("已将 {0} 窗口放大至 {1}×{2}。", cmd.TargetApp, newW, newH);
                    return null;
                }

                case SingleWindowAction.Shrink:
                {
                    Rectangle cur = (win.Maximized || win.Minimized)
                        ? new Rectangle(work.Left, work.Top, work.Width, work.Height)
                        : win.Bounds;
                    double factor = (win.Maximized || win.Minimized) ? 0.75 : 0.80;
                    int newW = Math.Max(minW, (int)Math.Round(cur.Width * factor));
                    int newH = Math.Max(minH, (int)Math.Round(cur.Height * factor));
                    if (!win.Maximized && !win.Minimized && newW >= cur.Width && newH >= cur.Height)
                        return cmd.TargetApp + " 已接近该窗口允许的最小尺寸。";
                    desired = win.At(ClampCenteredRect(work, cur, newW, newH));
                    successText = String.Format("已将 {0} 窗口缩小至 {1}×{2}。", cmd.TargetApp, newW, newH);
                    return null;
                }

                case SingleWindowAction.ResizeExact:
                {
                    if (cmd.Width < 240 || cmd.Height < 180 || cmd.Width > 7680 || cmd.Height > 4320)
                        return "目标尺寸超出合理范围（最小 240×180）。";
                    if (win.Min.Width > 0 && cmd.Width < win.Min.Width || win.Min.Height > 0 && cmd.Height < win.Min.Height)
                        return String.Format("目标尺寸 {0}×{1} 小于该窗口的最小尺寸（{2}×{3}）。", cmd.Width, cmd.Height, win.Min.Width, win.Min.Height);
                    if (cmd.Width > work.Width || cmd.Height > work.Height)
                        return String.Format("目标尺寸 {0}×{1} 超出当前显示器工作区（{2}×{3}）。", cmd.Width, cmd.Height, work.Width, work.Height);

                    Rectangle anchor = (win.Maximized || win.Minimized)
                        ? work
                        : win.Bounds;
                    desired = win.At(ClampCenteredRect(work, anchor, cmd.Width, cmd.Height));
                    successText = String.Format("已将 {0} 窗口调整为 {1}×{2}。", cmd.TargetApp, cmd.Width, cmd.Height);
                    return null;
                }

                case SingleWindowAction.MoveBy:
                {
                    Rectangle cur = GetEffectiveNormalBounds(win, work);
                    int w = Math.Min(work.Width, cur.Width);
                    int h = Math.Min(work.Height, cur.Height);
                    int x = Math.Max(work.Left, Math.Min(work.Right - w, cur.Left + cmd.DeltaX));
                    int y = Math.Max(work.Top, Math.Min(work.Bottom - h, cur.Top + cmd.DeltaY));
                    if (!win.Maximized && !win.Minimized && x == cur.Left && y == cur.Top)
                        return cmd.TargetApp + " 已经贴近屏幕边缘，无法继续向该方向移动。";
                    desired = win.At(new Rectangle(x, y, w, h));
                    string dirText = cmd.DeltaX < 0 ? "向左" : (cmd.DeltaX > 0 ? "向右" : (cmd.DeltaY < 0 ? "向上" : "向下"));
                    int dist = Math.Max(Math.Abs(cmd.DeltaX), Math.Abs(cmd.DeltaY));
                    successText = String.Format("已将 {0} {1}移动 {2} 像素。", cmd.TargetApp, dirText, dist);
                    return null;
                }

                case SingleWindowAction.SnapTopLeft:
                case SingleWindowAction.SnapTopRight:
                case SingleWindowAction.SnapBottomLeft:
                case SingleWindowAction.SnapBottomRight:
                {
                    Rectangle cur = GetEffectiveNormalBounds(win, work);
                    int w = cur.Width;
                    int h = cur.Height;
                    if (win.Resizable && (win.Maximized || (w > work.Width * 0.65 && h > work.Height * 0.65)))
                    {
                        w = Math.Max(minW, work.Width / 2);
                        h = Math.Max(minH, work.Height / 2);
                    }
                    w = Math.Min(work.Width, Math.Max(minW, w));
                    h = Math.Min(work.Height, Math.Max(minH, h));
                    bool isRight = cmd.Action == SingleWindowAction.SnapTopRight || cmd.Action == SingleWindowAction.SnapBottomRight;
                    bool isBottom = cmd.Action == SingleWindowAction.SnapBottomLeft || cmd.Action == SingleWindowAction.SnapBottomRight;
                    int x = isRight ? (work.Right - w) : work.Left;
                    int y = isBottom ? (work.Bottom - h) : work.Top;
                    desired = win.At(new Rectangle(x, y, w, h));
                    string cornerLabel = isRight ? (isBottom ? "右下角" : "右上角") : (isBottom ? "左下角" : "左上角");
                    successText = String.Format("已将 {0} 移到{1}。", cmd.TargetApp, cornerLabel);
                    return null;
                }

                case SingleWindowAction.MoveExact:
                {
                    Rectangle cur = GetEffectiveNormalBounds(win, work);
                    int w = Math.Min(work.Width, cur.Width);
                    int h = Math.Min(work.Height, cur.Height);
                    int rawX = cmd.TargetX;
                    int rawY = cmd.TargetY;
                    int x = Math.Max(work.Left, Math.Min(work.Right - w, rawX < work.Left ? work.Left + Math.Max(0, rawX) : rawX));
                    int y = Math.Max(work.Top, Math.Min(work.Bottom - h, rawY < work.Top ? work.Top + Math.Max(0, rawY) : rawY));
                    desired = win.At(new Rectangle(x, y, w, h));
                    successText = String.Format("已将 {0} 移动到位置 ({1}, {2})。", cmd.TargetApp, x, y);
                    return null;
                }

                case SingleWindowAction.MoveToNextScreen:
                case SingleWindowAction.MoveToPrimaryScreen:
                {
                    if (allWorkAreas == null || allWorkAreas.Count < 2)
                        return "当前仅检测到 1 个显示器，无法跨屏移动。";
                    int curIdx = 0;
                    int bestOverlap = -1;
                    for (int i = 0; i < allWorkAreas.Count; i++)
                    {
                        Rectangle inter = Rectangle.Intersect(allWorkAreas[i], win.Work);
                        int area = inter.Width * inter.Height;
                        if (area > bestOverlap) { bestOverlap = area; curIdx = i; }
                    }
                    int targetIdx = cmd.Action == SingleWindowAction.MoveToPrimaryScreen
                        ? 0
                        : ((curIdx + 1) % allWorkAreas.Count);
                    if (targetIdx == curIdx && cmd.Action == SingleWindowAction.MoveToPrimaryScreen)
                        return cmd.TargetApp + " 当前已在主显示器上。";
                    Rectangle targetWork = allWorkAreas[targetIdx];
                    Rectangle cur = GetEffectiveNormalBounds(win, work);
                    int w = Math.Min(targetWork.Width, Math.Max(minW, cur.Width));
                    int h = Math.Min(targetWork.Height, Math.Max(minH, cur.Height));
                    int x = targetWork.Left + (targetWork.Width - w) / 2;
                    int y = targetWork.Top + (targetWork.Height - h) / 2;
                    desired = win.At(new Rectangle(x, y, w, h));
                    desired.Work = targetWork;
                    successText = cmd.Action == SingleWindowAction.MoveToPrimaryScreen
                        ? ("已将 " + cmd.TargetApp + " 移回主屏幕。")
                        : ("已将 " + cmd.TargetApp + " 移到另一个屏幕。");
                    return null;
                }

                default:
                    return Help;
            }
        }

        private static Rectangle GetEffectiveNormalBounds(SplitWindow win, Rectangle work)
        {
            if (!win.Maximized && !win.Minimized && win.Bounds.Width >= 240 && win.Bounds.Height >= 180)
                return win.Bounds;
            if (win.Placement.Length != 0)
            {
                int pw = win.Placement.Normal.Right - win.Placement.Normal.Left;
                int ph = win.Placement.Normal.Bottom - win.Placement.Normal.Top;
                if (pw >= 240 && ph >= 180)
                    return new Rectangle(win.Placement.Normal.Left, win.Placement.Normal.Top, pw, ph);
            }
            return new Rectangle(
                work.Left + work.Width / 8,
                work.Top + work.Height / 8,
                (int)Math.Round(work.Width * 0.75),
                (int)Math.Round(work.Height * 0.75));
        }

        private static Rectangle ClampCenteredRect(Rectangle work, Rectangle anchor, int width, int height)
        {
            int w = Math.Min(work.Width, width);
            int h = Math.Min(work.Height, height);
            int cx = anchor.Left + anchor.Width / 2;
            int cy = anchor.Top + anchor.Height / 2;
            int x = cx - w / 2;
            int y = cy - h / 2;
            if (x < work.Left) x = work.Left;
            if (y < work.Top) y = work.Top;
            if (x + w > work.Right) x = work.Right - w;
            if (y + h > work.Bottom) y = work.Bottom - h;
            return new Rectangle(x, y, w, h);
        }

        internal string Arrange(string a, string b, bool preview)
        {
            lock (gate)
            {
                if (!Allowed(a) || !Allowed(b)) return "拒绝移动受保护或未明确指定的窗口。";
                var targets = Targets(a);
                targets.UnionWith(Targets(b));
                var all = read(targets, false);
                var pair = new SplitWindow[2];
                string problem = Select(a, all, true, out pair[0]) ?? Select(b, all, true, out pair[1]);
                if (problem != null) return problem;
                if (pair[0].Handle == pair[1].Handle) return "请选择两个不同窗口。";
                Rectangle work = pair[0].Work;
                int half = work.Width / 2;
                var desired = new[] { pair[0].At(new Rectangle(work.Left, work.Top, half, work.Height)),
                    pair[1].At(new Rectangle(work.Left + half, work.Top, work.Width - half, work.Height)) };
                for (int i = 0; i < 2; i++)
                {
                    double scale = pair[i].Dpi > 0 ? (double)pair[0].Dpi / pair[i].Dpi : 1;
                    if (pair[i].Min.Width * scale > desired[i].Bounds.Width || pair[i].Min.Height * scale > work.Height)
                        return "目标工作区小于窗口的最小尺寸。";
                }
                if (preview) return null;
                string error = Apply(pair, desired);
                if (error == null)
                {
                    original = pair;
                    singleOriginal = singleCurrent = null;
                }
                return error;
            }
        }

        internal string Swap()
        {
            lock (gate)
            {
                return current == null ? Missing : Apply(current,
                    new[] { current[0].At(current[1].Bounds), current[1].At(current[0].Bounds) });
            }
        }

        internal string Undo()
        {
            lock (gate)
            {
                if (current != null && original != null)
                {
                    string error = Apply(current, original);
                    if (error == null) current = original = null;
                    return error;
                }
                if (singleCurrent != null && singleOriginal != null)
                {
                    string error = ApplySingleUndo(singleCurrent, singleOriginal);
                    if (error == null) singleCurrent = singleOriginal = null;
                    return error;
                }
                return Missing;
            }
        }

        private SplitWindow[] Refresh(SplitWindow[] pair)
        {
            var all = read(new HashSet<string>(pair.Select(w => w.Process), StringComparer.OrdinalIgnoreCase), false);
            return pair.Select(w => all.Find(n => n.Handle == w.Handle && n.Pid == w.Pid &&
                n.Created == w.Created && n.ClassName == w.ClassName && n.Process == w.Process)).ToArray();
        }

        private SplitWindow RefreshSingle(SplitWindow win)
        {
            var all = read(new HashSet<string>(new[] { win.Process }, StringComparer.OrdinalIgnoreCase), true);
            return all.Find(n => n.Handle == win.Handle && n.Pid == win.Pid &&
                n.Created == win.Created && n.ClassName == win.ClassName && n.Process == win.Process);
        }

        private bool MatchesBoundsTarget(Rectangle actual, Rectangle expected)
        {
            if (actual == expected) return true;
            if (!usesNativeWin32) return false;
            // Qt5 (微信 4.x) / Electron (QQNT) 高 DPI 下存在 1–6px 边框/取整偏差，允许小幅容差
            return Math.Abs(actual.Left - expected.Left) <= 8 &&
                   Math.Abs(actual.Top - expected.Top) <= 8 &&
                   Math.Abs(actual.Width - expected.Width) <= 16 &&
                   Math.Abs(actual.Height - expected.Height) <= 16;
        }

        private bool VerifySingleOutcome(SplitWindow before, SplitWindow after, SingleWindowAction action, SplitWindow actual)
        {
            if (actual == null) return false;
            if (action == SingleWindowAction.Maximize)
                return actual.Maximized && !actual.Minimized;
            if (action == SingleWindowAction.Minimize)
                return actual.Minimized;
            if (action == SingleWindowAction.Restore && after.RestoreOnly)
                return !actual.Maximized && !actual.Minimized;
            return !actual.Maximized && !actual.Minimized &&
                   (MatchesBoundsTarget(actual.Bounds, after.Bounds) ||
                    (usesNativeWin32 && actual.Bounds != before.Bounds));
        }

        private string ApplySingle(SplitWindow before, SplitWindow after, SingleWindowAction action)
        {
            SplitWindow check = RefreshSingle(before);
            if (!before.Unchanged(check)) return Changed;
            if (!move(before, after)) return Changed;

            SplitWindow actual = null;
            bool ok = false;
            int attempts = usesNativeWin32 ? 6 : 1;
            for (int i = 0; i < attempts; i++)
            {
                if (usesNativeWin32) Thread.Sleep(40);
                actual = RefreshSingle(before);
                if (actual == null) return Changed;
                if (VerifySingleOutcome(before, after, action, actual))
                {
                    ok = true;
                    break;
                }
            }

            if (ok)
            {
                singleCurrent = actual;
                return null;
            }

            // 失败时仅当窗口状态未变才回滚，避免覆盖用户手动操作
            move(actual, before);
            return Changed;
        }

        private string ApplySingleUndo(SplitWindow before, SplitWindow after)
        {
            SplitWindow check = RefreshSingle(before);
            if (!before.Unchanged(check)) return Changed;
            if (!move(before, after)) return Changed;

            int attempts = usesNativeWin32 ? 6 : 1;
            for (int i = 0; i < attempts; i++)
            {
                if (usesNativeWin32) Thread.Sleep(40);
                SplitWindow actual = RefreshSingle(before);
                if (actual == null) return Changed;
                bool ok = actual.Maximized == after.Maximized && actual.Minimized == after.Minimized &&
                          (after.Maximized || after.Minimized || MatchesBoundsTarget(actual.Bounds, after.Bounds));
                if (ok) return null;
            }
            return Changed;
        }

        // 两个目标先一起核对，再逐窗复核，回滚也不得覆盖用户刚手动调整的位置。
        private string Apply(SplitWindow[] before, SplitWindow[] after)
        {
            var check = Refresh(before);
            if (!before[0].Unchanged(check[0]) || !before[1].Unchanged(check[1])) return Changed;
            int moved = 0;
            for (int i = 0; i < 2; i++)
            {
                if (!move(before[i], after[i])) break;
                moved++;
                if (usesNativeWin32) Thread.Sleep(30);
                var actual = Refresh(before);
                if (actual[i] == null || actual[i].Maximized != after[i].Maximized ||
                    (!after[i].Maximized && !MatchesBoundsTarget(actual[i].Bounds, after[i].Bounds)))
                    break;
                if (i == 1 && actual[0] != null &&
                    (after[0].Maximized || MatchesBoundsTarget(actual[0].Bounds, after[0].Bounds)))
                {
                    current = actual;
                    return null;
                }
                if (i == 0 && !before[1].Unchanged(actual[1])) break;
            }
            var latest = Refresh(before);
            for (int i = 0; i < moved; i++)
                if (latest[i] != null && latest[i].Maximized == after[i].Maximized &&
                    (after[i].Maximized || MatchesBoundsTarget(latest[i].Bounds, after[i].Bounds)))
                    move(latest[i], before[i]);
            return Changed;
        }
    }

    internal static class NativeSplit
    {
        private const int SW_SHOWNORMAL = 1;
        private const int SW_MAXIMIZE = 3;
        private const int SW_SHOWNOACTIVATE = 4;
        private const int SW_MINIMIZE = 6;
        private const int SW_RESTORE = 9;
        private const int WM_SYSCOMMAND = 0x0112;
        private const int SC_RESTORE = 0xF120;
        private const int WS_THICKFRAME = 0x00040000;
        private const int WS_MAXIMIZEBOX = 0x00010000;
        private const int WS_MINIMIZEBOX = 0x00020000;
        private const int WS_SYSMENU = 0x00080000;
        private const int WS_CHILD = 0x40000000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        [StructLayout(LayoutKind.Sequential)]
        internal struct Rect { internal int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct Placement { internal int Length, Flags, Show; internal Point Min, Max; internal Rect Normal; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Track { internal Point Reserved, MaxSize, MaxPosition, MinSize, MaxTrack; }
        private delegate bool EnumProc(IntPtr hwnd, IntPtr state);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc callback, IntPtr state);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmdShow);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, int cmd);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll")] private static extern int GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder value, int length);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder value, int length);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
        [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr hwnd, ref Placement placement);
        [DllImport("user32.dll")] private static extern bool SetWindowPlacement(IntPtr hwnd, ref Placement placement);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr other, int x, int y, int w, int h, int flags);
        [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int msg, IntPtr param, ref Track info, int flags, int timeout, out IntPtr result);
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeoutPtr(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, int flags, int timeout, out IntPtr result);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);

        internal static List<SplitWindow> Read(HashSet<string> apps)
        {
            return Read(apps, false);
        }

        internal static List<SplitWindow> Read(HashSet<string> apps, bool includeMinimized)
        {
            var result = new List<SplitWindow>();
            var ids = new Dictionary<int, string>();
            int own;
            using (var p = Process.GetCurrentProcess()) own = p.Id;
            foreach (string app in apps)
            {
                if (!WindowSplit.Allowed(app)) continue;
                foreach (var p in Process.GetProcessesByName(app))
                    using (p) if (p.Id != own) ids[p.Id] = app;
            }
            if (ids.Count == 0) return result;
            EnumWindows(delegate (IntPtr hwnd, IntPtr ignored)
            {
                int pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (!ids.ContainsKey(pid)) return true;
                SplitWindow w = Inspect(hwnd, pid, includeMinimized);
                if (w != null && apps.Contains(w.Process)) result.Add(w);
                return true;
            }, IntPtr.Zero);
            return result;
        }

        private static SplitWindow Inspect(IntPtr hwnd, int expected, bool includeMinimized)
        {
            try
            {
                int pid, cloaked;
                GetWindowThreadProcessId(hwnd, out pid);
                bool iconic = IsIconic(hwnd);
                // 严禁触碰 IsVisible==false 的系统托盘隐藏句柄
                if (pid != expected || !IsWindowVisible(hwnd) || (!includeMinimized && iconic) || !IsWindowEnabled(hwnd) ||
                    GetWindow(hwnd, 4) != IntPtr.Zero || DwmGetWindowAttribute(hwnd, 14, out cloaked, 4) != 0 || cloaked != 0)
                    return null;

                int style = GetWindowLong(hwnd, -16), ext = GetWindowLong(hwnd, -20);
                if ((style & WS_CHILD) != 0 || (ext & (WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)) != 0)
                    return null;

                // 兼容微信 4.x（Qt5）/ QQNT（Electron）/ QQ音乐等无传统 WS_CAPTION 的现代自绘窗口
                bool resizable = (style & WS_THICKFRAME) != 0;
                bool canMax = (style & WS_MAXIMIZEBOX) != 0 || resizable;
                bool canMin = (style & WS_MINIMIZEBOX) != 0 || (style & WS_SYSMENU) != 0 || resizable;
                if (!resizable && !canMax && !canMin) return null;

                using (var p = Process.GetProcessById(pid))
                {
                    if (!WindowSplit.Allowed(p.ProcessName) || AssistantPaths.RestrictedName(p.MainModule.FileName) ||
                        AssistantPaths.IsProtected(p.MainModule.FileName)) return null;
                    var cls = new StringBuilder(128);
                    var title = new StringBuilder(256);
                    GetClassName(hwnd, cls, cls.Capacity);
                    if (Regex.IsMatch(cls.ToString(), @"^#|lume|shell_traywnd|workerw|progman|Windows\.UI\.Core", RegexOptions.IgnoreCase)) return null;
                    GetWindowText(hwnd, title, title.Capacity);
                    Rect r;
                    if (title.Length == 0 || !GetWindowRect(hwnd, out r)) return null;
                    if (WindowActivator.ScoreWindowCandidate(new WindowCandidate
                    {
                        Hwnd = hwnd,
                        ProcessName = p.ProcessName,
                        ClassName = cls.ToString(),
                        Title = title.ToString(),
                        Width = r.Right - r.Left,
                        Height = r.Bottom - r.Top,
                        IsVisible = true,
                        IsIconic = iconic
                    }) < 80) return null;

                    var wp = new Placement { Length = Marshal.SizeOf(typeof(Placement)) };
                    if (!GetWindowPlacement(hwnd, ref wp)) return null;

                    Size minSize = new Size(320, 240);
                    var track = new Track();
                    IntPtr response;
                    if (SendMessageTimeout(hwnd, 0x24, IntPtr.Zero, ref track, 2, 200, out response) != IntPtr.Zero)
                    {
                        minSize = new Size(Math.Max(0, track.MinSize.X), Math.Max(0, track.MinSize.Y));
                    }

                    return new SplitWindow
                    {
                        Handle = hwnd,
                        Process = p.ProcessName,
                        Pid = pid,
                        Created = p.StartTime.ToFileTimeUtc(),
                        ClassName = cls.ToString(),
                        Title = title.ToString(),
                        Dpi = GetDpiForWindow(hwnd),
                        Resizable = resizable,
                        CanMaximize = canMax,
                        CanMinimize = canMin,
                        Bounds = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom),
                        Work = GetSafeWorkingArea(Screen.FromHandle(hwnd)),
                        Min = minSize,
                        Maximized = IsZoomed(hwnd),
                        Minimized = iconic,
                        Placement = wp
                    };
                }
            }
            catch { return null; }
        }

        internal static List<Rectangle> GetAllSafeWorkingAreas()
        {
            List<Rectangle> list = new List<Rectangle>();
            try
            {
                Screen[] screens = Screen.AllScreens;
                // 主显示器排在索引 0，方便「移到主屏」定位
                foreach (Screen s in screens.OrderByDescending(sc => sc.Primary))
                {
                    list.Add(GetSafeWorkingArea(s));
                }
            }
            catch { }
            return list;
        }

        /// <summary>
        /// 只读检测是否被可见的 Lume 顶部菜单栏遮挡工作区顶边，自动下移工作区顶边距，
        /// 避免贴边/拖动后的应用标题栏滑入顶部菜单栏下方导致无法用鼠标拖动窗口（零修改、零点击 Lume）。
        /// </summary>
        internal static Rectangle GetSafeWorkingArea(Screen screen)
        {
            if (screen == null) return Rectangle.Empty;
            Rectangle work = screen.WorkingArea;
            Rectangle mon = screen.Bounds;
            try
            {
                int topInset = FindVisibleTopLumeBarBottom(mon);
                if (topInset > work.Top && topInset < work.Bottom - 240)
                {
                    work = Rectangle.FromLTRB(work.Left, topInset, work.Right, work.Bottom);
                }
            }
            catch { }
            return work;
        }

        private static int FindVisibleTopLumeBarBottom(Rectangle mon)
        {
            int maxBottom = mon.Top;
            EnumWindows(delegate (IntPtr hwnd, IntPtr ignored)
            {
                try
                {
                    if (!IsWindowVisible(hwnd)) return true;
                    int cloaked;
                    if (DwmGetWindowAttribute(hwnd, 14, out cloaked, 4) == 0 && cloaked != 0) return true;
                    Rect r;
                    if (!GetWindowRect(hwnd, out r)) return true;
                    int w = r.Right - r.Left;
                    int h = r.Bottom - r.Top;
                    if (h < 18 || h > 84 || w < mon.Width / 2) return true;
                    if (r.Top > mon.Top + 6 || r.Bottom <= mon.Top) return true;
                    if (r.Right <= mon.Left + 20 || r.Left >= mon.Right - 20) return true;

                    int pid;
                    GetWindowThreadProcessId(hwnd, out pid);
                    if (pid <= 0) return true;
                    using (var p = Process.GetProcessById(pid))
                    {
                        if (p.ProcessName.IndexOf("Lume", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            if (r.Bottom > maxBottom) maxBottom = r.Bottom;
                        }
                    }
                }
                catch { }
                return true;
            }, IntPtr.Zero);
            return maxBottom;
        }

        internal static bool Move(SplitWindow expected, SplitWindow destination)
        {
            IntPtr hwnd = expected.Handle;
            if (!expected.Unchanged(Inspect(hwnd, expected.Pid, expected.Minimized))) return false;

            if (destination.Minimized)
                return ShowWindow(hwnd, SW_MINIMIZE) || IsIconic(hwnd);

            if (destination.Maximized)
                return ShowWindow(hwnd, SW_MAXIMIZE) || IsZoomed(hwnd);

            if (destination.RestoreOnly)
            {
                bool wasZoomed = IsZoomed(hwnd);
                bool wasIconic = IsIconic(hwnd);
                ShowWindow(hwnd, SW_RESTORE);
                if (!IsZoomed(hwnd) && !IsIconic(hwnd)) return true;

                // 部分 Qt5（微信 4.x）/ Electron（QQNT）自绘窗口异步处理 SW_RESTORE 或依赖 WM_SYSCOMMAND(SC_RESTORE)
                Thread.Sleep(40);
                if (!IsZoomed(hwnd) && !IsIconic(hwnd)) return true;

                IntPtr scResult;
                SendMessageTimeoutPtr(hwnd, WM_SYSCOMMAND, new IntPtr(SC_RESTORE), IntPtr.Zero, 2, 300, out scResult);
                Thread.Sleep(50);
                if (!IsZoomed(hwnd) && !IsIconic(hwnd)) return true;

                if (expected.Placement.Length != 0 &&
                    expected.Placement.Normal.Right > expected.Placement.Normal.Left &&
                    expected.Placement.Normal.Bottom > expected.Placement.Normal.Top)
                {
                    var norm = expected.Placement;
                    norm.Show = SW_SHOWNORMAL;
                    SetWindowPlacement(hwnd, ref norm);
                    Thread.Sleep(40);
                }
                return (!wasZoomed || !IsZoomed(hwnd)) && (!wasIconic || !IsIconic(hwnd));
            }

            if (destination.Placement.Length != 0)
            {
                var original = destination.Placement;
                original.Show = destination.Maximized ? SW_MAXIMIZE : SW_SHOWNOACTIVATE;
                return SetWindowPlacement(hwnd, ref original);
            }

            if (expected.Minimized)
            {
                ShowWindow(hwnd, SW_RESTORE);
                Thread.Sleep(40);
            }
            else if (expected.Maximized)
            {
                ShowWindow(hwnd, SW_RESTORE);
                Thread.Sleep(40);
                if (IsZoomed(hwnd))
                {
                    IntPtr scResult;
                    SendMessageTimeoutPtr(hwnd, WM_SYSCOMMAND, new IntPtr(SC_RESTORE), IntPtr.Zero, 2, 300, out scResult);
                    Thread.Sleep(45);
                }
            }

            Rectangle b = destination.Bounds;
            return SetWindowPos(hwnd, IntPtr.Zero, b.Left, b.Top, b.Width, b.Height, 0x0014);
        }
    }
}
