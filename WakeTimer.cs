using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("절전과 켜기 예약")]
[assembly: AssemblyVersion("4.1.0.0")]

static class Native
{
    [DllImport("kernel32.dll")]
    public static extern uint SetThreadExecutionState(uint flags);
    [DllImport("powrprof.dll")]
    public static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
    [DllImport("powrprof.dll")]
    public static extern uint PowerReadACValueIndex(IntPtr root, IntPtr scheme, ref Guid sub, ref Guid setting, out uint value);
    [DllImport("powrprof.dll")]
    public static extern uint PowerReadDCValueIndex(IntPtr root, IntPtr scheme, ref Guid sub, ref Guid setting, out uint value);
    [DllImport("powrprof.dll")]
    public static extern uint PowerWriteACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, uint value);
    [DllImport("powrprof.dll")]
    public static extern uint PowerWriteDCValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, uint value);
    [DllImport("powrprof.dll")]
    public static extern uint PowerSetActiveScheme(IntPtr root, ref Guid scheme);
    [DllImport("kernel32.dll")]
    public static extern ulong GetTickCount64();
    [DllImport("kernel32.dll")]
    public static extern bool QueryUnbiasedInterruptTime(out ulong time);
    [DllImport("kernel32.dll")]
    public static extern IntPtr LocalFree(IntPtr mem);
    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr window, int what, ref int value, int size);
}

// 작업 스케줄러에 쓰는 예약 이름
static class Booking
{
    // AppData 는 누가 띄웠느냐에 따라 다른 폴더로 돌려질 수 있어, 프로그램 파일 옆에 저장한다.
    public static string DataDir { get { return Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "WakeTimerData"); } }
#if TEST
    public const string Wake = "WakeTimerTestOnly";
    public const string Sleep = "SleepTimerTestOnly";
    public const string RoutineWake = "WakeRoutineTestOnly";
    public const string RoutineSleep = "SleepRoutineTestOnly";
#else
    public const string Wake = "WakeFromSleepOnce";
    public const string Sleep = "SleepOnce";
    public const string RoutineWake = "WakeRoutine";
    public const string RoutineSleep = "SleepRoutine";
#endif
}

// 윈도우 작업 스케줄러에 1회용 예약을 넣고 빼는 부분
static class Scheduler
{
    const string Stamp = "yyyy-MM-ddTHH:mm:ss";

    static dynamic Root()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
        service.Connect();
        return new object[] { service, service.GetFolder("\\") };
    }

    // 폴더 전체를 훑어 찾는다. 없을 때 생기는 예외를 다른 오류와 섞지 않기 위해서다.
    static dynamic Find(dynamic folder, string name)
    {
        foreach (dynamic task in folder.GetTasks(1))
            if (string.Equals((string)task.Name, name, StringComparison.OrdinalIgnoreCase)) return task;
        return null;
    }

    public static DateTime? Current(string name)
    {
        dynamic task = Find(Root()[1], name);
        if (task == null || !(bool)task.Enabled) return null;
        if ((name == Booking.Wake || name == Booking.RoutineWake) && !(bool)task.Definition.Settings.WakeToRun) return null;
        DateTime next = (DateTime)task.NextRunTime;
        return next > DateTime.Now ? (DateTime?)next : null;
    }

    static dynamic NewTask(dynamic service, bool wake, string limit, string arguments)
    {
        dynamic def = service.NewTask(0);
        def.RegistrationInfo.Description = "절전과 켜기 예약 프로그램이 만든 예약";
        def.Settings.WakeToRun = wake;
        def.Settings.DisallowStartIfOnBatteries = false;
        def.Settings.StopIfGoingOnBatteries = false;
        def.Settings.StartWhenAvailable = false;
        def.Settings.MultipleInstances = 2;
        def.Settings.ExecutionTimeLimit = limit;
        def.Principal.LogonType = 3;
        def.Principal.RunLevel = 0;
        dynamic action = def.Actions.Create(0);
        action.Path = Application.ExecutablePath;
        action.Arguments = arguments;
        return def;
    }

    static void Register(string name, DateTime at, DateTime end, bool wake, string limit, string arguments)
    {
        dynamic root = Root();
        dynamic def = NewTask(root[0], wake, limit, arguments);
        def.Settings.DeleteExpiredTaskAfter = "PT0S";
        dynamic trigger = def.Triggers.Create(1);
        trigger.StartBoundary = at.ToString(Stamp, CultureInfo.InvariantCulture);
        trigger.EndBoundary = end.ToString(Stamp, CultureInfo.InvariantCulture);
        root[1].RegisterTaskDefinition(name, def, 6, null, null, 3, null);

        DateTime? saved = Current(name);
        if (saved == null || Math.Abs((saved.Value - at).TotalSeconds) > 1)
            throw new InvalidOperationException("예약이 제대로 등록되지 않았어요.");
    }

    public static void RegisterWake(DateTime at, int keepMinutes)
    {
        Register(Booking.Wake, at, at.AddDays(1), true, "PT" + (keepMinutes + 10) + "M", "--keep-awake " + keepMinutes);
    }

    // 잠든 시간까지 실행 시간으로 세어 중간에 꺼지면 설정을 못 되돌리므로 실행 시간 제한을 두지 않는다.
    public static void RegisterSleep(DateTime at, bool bypassAway)
    {
        Register(Booking.Sleep, at, at.AddMinutes(2), false, "PT0S",
            "--sleep " + at.ToString(Stamp, CultureInfo.InvariantCulture) + " " + (bypassAway ? "1" : "0"));
    }

    static int DayMask(Slot slot, bool wake)
    {
        int mask = 0;
        for (int d = 0; d < 7; d++)
        {
            if ((slot.Days >> d & 1) == 0) continue;
            // 작업 스케줄러는 일요일이 1번 비트다. 자정을 넘겨 끝나면 끝나는 날은 다음 요일이다.
            int day = (d + (!wake && slot.Overnight ? 1 : 0)) % 7;
            mask |= 1 << ((day + 1) % 7);
        }
        return mask;
    }

    // 저장된 시간대가 하나도 빠짐없이 작업 스케줄러에 그대로 걸려 있으면 true
    public static bool Matches(RoutineData data, bool wake)
    {
        dynamic task = Find(Root()[1], wake ? Booking.RoutineWake : Booking.RoutineSleep);
        if (task == null) return false;
        List<string> want = new List<string>(), got = new List<string>();
        foreach (Slot slot in data.Slots)
            want.Add(DayMask(slot, wake) + " " + DateTime.Today.AddMinutes(wake ? slot.Start : slot.End).ToString("HH:mm", CultureInfo.InvariantCulture));
        dynamic list = task.Definition.Triggers;
        for (int i = 1; i <= (int)list.Count; i++)
        {
            dynamic t = list[i];
            if ((int)t.Type != 3 || !(bool)t.Enabled || (int)t.WeeksInterval != 1) return false;
            got.Add((int)t.DaysOfWeek + " " + ((string)t.StartBoundary).Substring(11, 5));
        }
        want.Sort(StringComparer.Ordinal);
        got.Sort(StringComparer.Ordinal);
        return string.Join("|", want) == string.Join("|", got);
    }

    // 루틴: 시간대마다 매주 되풀이되는 방아쇠를 하나씩 단다.
    static void RegisterWeekly(RoutineData data, bool wake)
    {
        string name = wake ? Booking.RoutineWake : Booking.RoutineSleep;
        dynamic root = Root();
        dynamic def = NewTask(root[0], wake, "PT0S", wake ? "--routine-wake" : "--routine-sleep");
        // 앞선 알림창이 남아 있어도 다음 차례가 막히지 않게 한다. 중복은 프로그램이 스스로 거른다.
        def.Settings.MultipleInstances = 0;
        foreach (Slot slot in data.Slots)
        {
            dynamic trigger = def.Triggers.Create(3);
            trigger.DaysOfWeek = (short)DayMask(slot, wake);
            trigger.WeeksInterval = (short)1;
            trigger.StartBoundary = DateTime.Today.AddMinutes(wake ? slot.Start : slot.End).ToString(Stamp, CultureInfo.InvariantCulture);
        }
        root[1].RegisterTaskDefinition(name, def, 6, null, null, 3, null);
        // 스케줄러가 계산한 다음 시각이 우리가 계산한 것과 같은지 맞춰 본다.
        DateTime now = DateTime.Now;
        DateTime? want = wake ? data.NextStart(now) : data.NextEnd(now);
        DateTime? got = Current(name);
        if (want == null || got == null || Math.Abs((got.Value - want.Value).TotalSeconds) > 1)
            throw new InvalidOperationException("루틴이 제대로 등록되지 않았어요.");
    }

    public static void RegisterRoutine(RoutineData data)
    {
        RegisterWeekly(data, true);
        RegisterWeekly(data, false);
    }

    public static void RunNow(string name)
    {
        dynamic task = Find(Root()[1], name);
        if (task != null) task.Run(null);
    }

    // 예약이 가리키는 파일이 지금 이 파일이 아니면 true
    public static bool Moved(string name)
    {
        dynamic task = Find(Root()[1], name);
        if (task == null) return false;
        string path = (string)task.Definition.Actions[1].Path;
        return !string.Equals(path, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase);
    }

    // 1회 예약과 루틴을 통틀어 가장 가까운 켜기 시각
    public static DateTime? NextWake()
    {
        DateTime? a = Current(Booking.Wake), b = Current(Booking.RoutineWake);
        if (a == null) return b;
        return b == null || a < b ? a : b;
    }

    public static void Cancel(string name)
    {
        dynamic folder = Root()[1];
        if (Find(folder, name) != null) folder.DeleteTask(name, 0);
    }

    // 전원 옵션의 "절전 모드 해제 타이머 허용"이 "사용"인지
    public static bool WakeTimersAllowed()
    {
        IntPtr scheme;
        if (Native.PowerGetActiveScheme(IntPtr.Zero, out scheme) != 0) return false;
        try
        {
            Guid sub = new Guid("238c9fa8-0aad-41ed-83f4-97be242c8f20");
            Guid setting = new Guid("bd3b718a-0680-4d9d-8ab2-e1d2b4ac806d");
            uint value;
            bool battery = SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline;
            uint rc = battery
                ? Native.PowerReadDCValueIndex(IntPtr.Zero, scheme, ref sub, ref setting, out value)
                : Native.PowerReadACValueIndex(IntPtr.Zero, scheme, ref sub, ref setting, out value);
            return rc == 0 && value == 1;
        }
        finally { Native.LocalFree(scheme); }
    }
}

// 다른 프로그램이 "자리 비움 모드"를 요청해 두면 절전 명령이 와도 윈도우가 실제로는 잠들지 않는다.
// 절전하는 동안만 전원 옵션의 "자리 비움 모드 정책 허용"을 끄고, 끝나면 원래 값으로 되돌린다.
static class AwayMode
{
    static Guid sub = new Guid("238c9fa8-0aad-41ed-83f4-97be242c8f20");
    static Guid setting = new Guid("25dfa149-5dd1-4736-b5ab-e8a37b5b8187");

    static string Marker
    {
        get
        {
            string dir = Booking.DataDir;
#if TEST
            return Path.Combine(dir, "away-restore-test.txt");
#else
            return Path.Combine(dir, "away-restore.txt");
#endif
        }
    }

    static bool ActiveScheme(out Guid id)
    {
        IntPtr ptr;
        id = Guid.Empty;
        if (Native.PowerGetActiveScheme(IntPtr.Zero, out ptr) != 0) return false;
        try { id = (Guid)Marshal.PtrToStructure(ptr, typeof(Guid)); return true; }
        finally { Native.LocalFree(ptr); }
    }

    static bool OnBattery { get { return SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline; } }

#if TEST
    // 시험판은 실제 전원 설정 대신 이 값만 바꾼다.
    public static uint Fake = 1;
    static uint Read(Guid scheme, bool dc, out uint value) { value = Fake; return 0; }
    static uint Write(Guid scheme, bool dc, uint value) { Fake = value; return 0; }
#else
    static uint Read(Guid scheme, bool dc, out uint value)
    {
        IntPtr ptr = Marshal.AllocHGlobal(16);
        try
        {
            Marshal.StructureToPtr(scheme, ptr, false);
            return dc ? Native.PowerReadDCValueIndex(IntPtr.Zero, ptr, ref sub, ref setting, out value)
                      : Native.PowerReadACValueIndex(IntPtr.Zero, ptr, ref sub, ref setting, out value);
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    static uint Write(Guid scheme, bool dc, uint value)
    {
        uint rc = dc ? Native.PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, value)
                     : Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, value);
        Guid active;
        // 지금 쓰는 전원 계획일 때만 다시 적용한다. 다른 계획으로 바꿔 놓지 않기 위해서다.
        if (rc == 0 && ActiveScheme(out active) && active == scheme)
            rc = Native.PowerSetActiveScheme(IntPtr.Zero, ref scheme);
        return rc;
    }
#endif

    public static bool Allowed()
    {
        Guid scheme; uint value;
        return ActiveScheme(out scheme) && Read(scheme, OnBattery, out value) == 0 && value != 0;
    }

    public static void Disable()
    {
        Guid scheme; uint value; bool dc = OnBattery;
        if (!ActiveScheme(out scheme) || Read(scheme, dc, out value) != 0)
            throw new InvalidOperationException("전원 설정을 읽지 못했어요.");
        if (value == 0) return;
        // 도중에 꺼져도 다음 실행 때 되돌릴 수 있게 원래 값을 먼저 적어 둔다.
        Directory.CreateDirectory(Path.GetDirectoryName(Marker));
        File.WriteAllText(Marker, scheme + "|" + (dc ? "DC" : "AC") + "|" + value);
        uint rc = Write(scheme, dc, 0);
        uint now;
        if (rc != 0 || Read(scheme, dc, out now) != 0 || now != 0)
        {
            Restore();
            throw new InvalidOperationException("자리 비움 모드를 끄지 못했어요.");
        }
    }

    // 적어 둔 값이 있으면 되돌린다. 되돌린 것을 확인한 뒤에만 기록을 지운다.
    public static bool Restore()
    {
        try
        {
            if (!File.Exists(Marker)) return true;
            string[] parts = File.ReadAllText(Marker).Trim().Split('|');
            Guid scheme; uint value, now;
            if (parts.Length != 3 || !Guid.TryParse(parts[0], out scheme) || !uint.TryParse(parts[2], out value)) return false;
            bool dc = parts[1] == "DC";
            if (Write(scheme, dc, value) != 0 || Read(scheme, dc, out now) != 0 || now != value) return false;
            File.Delete(Marker);
            return true;
        }
        catch (Exception) { return false; }
    }
}

// 실제로 잠들었던 시간(초)을 잰다. 하나는 잠든 시간을 세고 하나는 세지 않아서 차이가 곧 잠든 시간이다.
class SleepMeter
{
    readonly ulong wall = Native.GetTickCount64();
    readonly ulong active = Active();
    static ulong Active() { ulong t; Native.QueryUnbiasedInterruptTime(out t); return t / 10000; }
    public double Seconds() { return ((double)(Native.GetTickCount64() - wall) - (double)(Active() - active)) / 1000; }
}

// 화살표를 누르면 끝에서 처음으로 돌아오는 숫자 칸
class WrapUpDown : NumericUpDown
{
    readonly int low, high;
    int last;
    public WrapUpDown(int low, int high) { this.low = low; this.high = high; }
    protected override void OnValueChanged(EventArgs e) { last = (int)Value; base.OnValueChanged(e); }
    void Step(int delta)
    {
        if (UserEdit) ValidateEditText();
        int span = high - low + 1;
        Value = low + (((int)Value - low + delta) % span + span) % span;
    }
    // 입력 중인 글자를 확정하지 않고 읽기만 한다.
    public int Peek()
    {
        int n;
        return UserEdit && int.TryParse(Text, out n) && n >= Minimum && n <= Maximum ? n : last;
    }
    protected override void UpdateEditText()
    {
        base.UpdateEditText();
        if (low == 0 && Text.Length == 1) { ChangingText = true; Text = Text.PadLeft(2, '0'); }
    }
    public override void UpButton() { Step((int)Increment); }
    public override void DownButton() { Step(-(int)Increment); }
}

// 숫자 칸을 담는 틀. 기본 화살표가 놓이는 오른쪽 끝은 틀 밖으로 밀어내 보이지 않게 한다.
class NumBox : Panel
{
    readonly WrapUpDown n;
    public NumBox(WrapUpDown n, Color back) { this.n = n; BackColor = back; Controls.Add(n); }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        int extra = n.Width - n.Controls[1].Width;
        if (n.Left != 0 || n.Width != Width + extra) n.SetBounds(0, n.Top, Width + extra, n.Height);
        if (n.Top != (Height - n.Height) / 2) n.Top = (Height - n.Height) / 2;
    }
}

// 절전 명령을 내리고, 정말 잠들었는지 재서 알려 주는 부분
static class Sleeper
{
    static bool Suspend()
    {
#if TEST
        File.AppendAllText(Application.ExecutablePath + ".log", "suspend called, away=" + AwayMode.Fake + "\r\n");
        return true;
#else
        // 세 번째 값이 false 여야 예약 깨우기가 살아 있다.
        return Application.SetSuspendState(PowerState.Suspend, false, false);
#endif
    }

    // 성공하면 null, 아니면 보여 줄 문구를 돌려준다.
    public static string Go(bool bypassAway)
    {
        bool accepted = false, restored = true;
        double slept = 0;
        string error = null;
        try
        {
            if (bypassAway) AwayMode.Disable();
            SleepMeter meter = new SleepMeter();
            accepted = Suspend();
            // 명령이 받아들여져도 실제로 잠들기까지 몇 초 걸릴 수 있어 기다려 본다.
            for (int i = 0; accepted && i < 60 && (slept = meter.Seconds()) < 1; i++) Thread.Sleep(250);
#if TEST
            if (File.Exists(Application.ExecutablePath + ".slept")) slept = 100;
#endif
        }
        catch (Exception e) { error = e.Message; }
        finally { if (bypassAway) restored = AwayMode.Restore(); }
        if (!restored) return "자리 비움 모드를 되돌리지 못했어요. 이 프로그램을 다시 열면 한 번 더 시도해요.";
        if (error != null) return "절전에 들어가지 못했어요. " + error;
        if (slept >= 1) return null;
        return bypassAway
            ? "절전에 들어가지 못했어요. 다른 프로그램이나 윈도우가 막았을 수 있어요. 시작 메뉴에서 절전을 눌러 보세요."
            : "실제로는 잠들지 않았어요. 다른 프로그램이 컴퓨터를 켜 두고 있을 수 있으니, 다음에는 \"예, 끄고 절전\"을 골라 보세요.";
    }

    // 전원 설정을 바꾸기 전에 먼저 묻는다. 취소하면 false.
    public static bool AskAway(IWin32Window owner, out bool bypassAway)
    {
        bypassAway = false;
        if (!AwayMode.Allowed()) return true;
        DialogResult r;
        using (AskForm ask = new AskForm()) r = ask.ShowDialog(owner);
        bypassAway = r == DialogResult.Yes;
        return r != DialogResult.Cancel;
    }
}

// 색, 글꼴, 그리기 도구. 밤(짙은 솔색)과 새벽(살구색)을 바탕으로 한다.
static class Ui
{
    public const string AppName = "절전과 켜기 예약";
    public static readonly Color Ink = Color.FromArgb(20, 44, 39);
    public static readonly Color Soft = Color.FromArgb(80, 100, 94);
    public static readonly Color Paper = Color.FromArgb(235, 242, 239);
    public static readonly Color Card = Color.White;
    public static readonly Color Line = Color.FromArgb(205, 219, 214);
    public static readonly Color Muted = Color.FromArgb(219, 229, 225);
    public static readonly Color Faint = Color.FromArgb(132, 150, 144);
    public static readonly Color Accent = Color.FromArgb(15, 118, 106);
    public static readonly Color AccentDeep = Color.FromArgb(10, 94, 85);
    public static readonly Color Tint = Color.FromArgb(222, 241, 236);
    public static readonly Color Danger = Color.FromArgb(178, 52, 40);
    public static readonly Color DangerTint = Color.FromArgb(252, 234, 230);
    public static readonly Color Night = Color.FromArgb(17, 49, 44);
    public static readonly Color NightLift = Color.FromArgb(36, 75, 68);
    public static readonly Color NightSoft = Color.FromArgb(172, 201, 193);
    public static readonly Color SunInk = Color.FromArgb(196, 112, 28);
    public static readonly Color Dawn = Color.FromArgb(255, 184, 112);

    public const string Moon = "", Sun = "", Calendar = "", Repeat = "", Trash = "", Plus = "",
        Save = "", Cross = "", Check = "", Info = "", Warn = "", Power = "",
        Up = "", Down = "", Left1 = "", Right1 = "", Clock = "", Pause = "";

    static readonly CultureInfo Ko = new CultureInfo("ko-KR");
    public static readonly float K = ReadScale();
    static readonly string Face = Pick("Noto Sans KR");
    static readonly string FaceMedium = Pick("Noto Sans KR Medium");
    static readonly string FaceIcon = Pick("Segoe Fluent Icons", "Segoe MDL2 Assets");
    static readonly Dictionary<string, Font> fonts = new Dictionary<string, Font>();

    static float ReadScale()
    {
#if TEST
        string force = Environment.GetEnvironmentVariable("WAKETIMER_SCALE");
        if (!string.IsNullOrEmpty(force)) return float.Parse(force, CultureInfo.InvariantCulture);
#endif
        using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96F;
    }

    static string Pick(params string[] names)
    {
        foreach (string n in names)
            using (Font f = new Font(n, 10F))
                if (f.Name == n) return n;
        return "맑은 고딕";
    }

    // 글자 크기도 화면 배율을 한 값(K)으로만 키운다.
    static Font Make(string face, float pt, FontStyle style)
    {
        string key = face + pt + style;
        Font f;
        if (!fonts.TryGetValue(key, out f)) fonts[key] = f = new Font(face, pt * 96F / 72F * K, style, GraphicsUnit.Pixel);
        return f;
    }

    public static Font Body(float pt) { return Make(Face, pt, FontStyle.Regular); }
    public static Font Medium(float pt) { return Make(FaceMedium, pt, FontStyle.Regular); }
    public static Font Bold(float pt) { return Make(Face, pt, FontStyle.Bold); }
    public static Font Glyph(float pt) { return Make(FaceIcon, pt, FontStyle.Regular); }
    public static int Px(float v) { return (int)Math.Round(v * K); }

    public static GraphicsPath Round(RectangleF r, float radius)
    {
        GraphicsPath p = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d < 1) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void Fill(Graphics g, RectangleF r, float radius, Color c)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        using (GraphicsPath p = Round(r, radius))
        using (SolidBrush b = new SolidBrush(c)) g.FillPath(b, p);
    }

    public static void Stroke(Graphics g, RectangleF r, float radius, Color c, float width, bool dash)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        r.Inflate(-width / 2, -width / 2);
        using (GraphicsPath p = Round(r, radius - width / 2))
        using (Pen pen = new Pen(c, width))
        {
            if (dash) pen.DashPattern = new float[] { 4, 3 };
            g.DrawPath(pen, p);
        }
    }

    public static void Text(Graphics g, string text, Font font, Rectangle r, Color c, TextFormatFlags flags)
    {
        TextRenderer.DrawText(g, text, font, r, c, flags | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }

    public static int IconWide(Font f) { return (int)Math.Ceiling(f.Size); }

    public static void Icon1(Graphics g, string glyph, Font f, RectangleF r, Color c, bool center)
    {
        using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic))
        using (SolidBrush b = new SolidBrush(c))
        {
            sf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.NoClip;
            sf.LineAlignment = StringAlignment.Center;
            sf.Alignment = center ? StringAlignment.Center : StringAlignment.Near;
            TextRenderingHint old = g.TextRenderingHint;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.DrawString(glyph, f, b, r, sf);
            g.TextRenderingHint = old;
        }
    }

    public static string[] Wrap(string text, Font font, int width)
    {
        List<string> lines = new List<string>();
        foreach (string part in text.Split('\n'))
        {
            string line = "";
            foreach (string word in part.Split(' '))
            {
                string more = line == "" ? word : line + " " + word;
                if (line != "" && Wide(more, font) > width) { lines.Add(line); line = word; }
                else line = more;
            }
            lines.Add(line);
        }
        return lines.ToArray();
    }

    static readonly Graphics ruler = Graphics.FromImage(new Bitmap(1, 1));

    public const TextFormatFlags Center = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;
    public const TextFormatFlags Middle = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;

    public static int Wide(string text, Font font)
    {
        return TextRenderer.MeasureText(ruler, text, font, new Size(9999, 999), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width;
    }

    // 아이콘과 글자를 한 덩어리로 가운데에 놓는다.
    public static void IconText(Graphics g, string icon, string text, Font font, float iconPt, Rectangle r, Color c)
    {
        if (icon == null) { Text(g, text, font, r, c, Center); return; }
        Font glyph = Glyph(iconPt);
        int iw = IconWide(glyph), gap = Px(9), tw = Wide(text, font), x = r.X + (r.Width - iw - gap - tw) / 2;
        Icon1(g, icon, glyph, new Rectangle(x, r.Y, iw, r.Height), c, true);
        Text(g, text, font, new Rectangle(x + iw + gap, r.Y, tw + Px(4), r.Height), c, Middle);
    }

    public static IconLabel AddLabel(Control parent, string icon, string text, int x, int y, int w, int h, Font font, Color color)
    {
        IconLabel l = new IconLabel();
        l.Icon = icon; l.Text = text; l.Font = font; l.ForeColor = color;
        l.SetBounds(x, y, w, h);
        parent.Controls.Add(l);
        return l;
    }

    public static void AddButton(Control parent, FlatBtn b, string icon, string text, int x, int y, int w, int h, Kind kind, int tab)
    {
        b.Icon = icon; b.Text = text; b.Kind = kind;
        b.Font = kind == Kind.Primary || kind == Kind.Alarm ? Bold(11F) : Medium(10.5F);
        b.SetBounds(x, y, w, h);
        b.TabIndex = tab;
        parent.Controls.Add(b);
    }

    public static string Nice(DateTime t)
    {
        string day = t.Date == DateTime.Today ? "오늘" : t.Date == DateTime.Today.AddDays(1) ? "내일" : t.ToString("M월 d일", Ko);
        return day + " " + Time(t);
    }

    public static string Time(DateTime t) { return t.ToString("tt h:mm", Ko); }

    public static string LongDay(DateTime t)
    {
        return (t.Date == DateTime.Today ? "오늘, " : t.Date == DateTime.Today.AddDays(1) ? "내일, " : "") + t.ToString("M월 d일 dddd", Ko);
    }

    public static string Left(DateTime t)
    {
        int mins = (int)Math.Ceiling((t - DateTime.Now).TotalMinutes);
        return mins >= 1440 ? (mins / 1440) + "일 " + (mins % 1440 / 60) + "시간" :
               mins >= 60 ? (mins / 60) + "시간 " + (mins % 60) + "분" : mins + "분";
    }

    // 화면 배율은 창을 다 만든 뒤 한 번만 적용한다.
    public static void ScaleOnce(Form f) { f.Scale(new SizeF(K, K)); }

    public static void Setup(Form f, int w, int h, Color back)
    {
        f.AutoScaleMode = AutoScaleMode.None;
        f.Text = AppName;
        f.Font = Body(10F);
        f.BackColor = back;
        f.ForeColor = Ink;
        f.FormBorderStyle = FormBorderStyle.FixedSingle;
        f.MaximizeBox = false;
        f.StartPosition = FormStartPosition.CenterScreen;
        f.ClientSize = new Size(w, h);
        try { f.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (Exception) { }
        // 제목 줄도 같은 밤색으로. 지원하지 않는 윈도우에서는 아무 일도 일어나지 않는다.
        f.HandleCreated += delegate
        {
            try
            {
                int dark = 1, cap = ColorTranslator.ToWin32(Night), text = ColorTranslator.ToWin32(Color.White);
                Native.DwmSetWindowAttribute(f.Handle, 20, ref dark, 4);
                Native.DwmSetWindowAttribute(f.Handle, 35, ref cap, 4);
                Native.DwmSetWindowAttribute(f.Handle, 36, ref text, 4);
            }
            catch (Exception) { }
        };
    }
}

enum Kind { Primary, Quiet, Danger, Alarm, Ghost, Add, Night, Dawn }

class FlatBtn : Button
{
    public string Icon;
    public bool IconOnly, IconPlain;
    public Kind Kind;
    public float Radius;
    bool hot, down;

    public FlatBtn()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
    }

    protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Parent.BackColor);
        bool on = Enabled, h = hot && on;
        Color back, fore, edge = Color.Empty;
        switch (Kind)
        {
            case Kind.Primary: back = h ? Ui.AccentDeep : Ui.Accent; fore = Color.White; break;
            case Kind.Alarm: back = Ui.Danger; fore = Color.White; break;
            case Kind.Dawn: back = h ? Color.FromArgb(255, 203, 148) : Ui.Dawn; fore = Ui.Night; break;
            case Kind.Night: back = h ? Color.FromArgb(50, 95, 86) : Ui.NightLift; fore = Color.White; break;
            case Kind.Danger: back = h ? Ui.DangerTint : Ui.Card; fore = Ui.Danger; edge = Ui.Line; break;
            case Kind.Ghost: back = h ? (IconPlain ? Ui.Muted : IconOnly ? Ui.DangerTint : Ui.Muted) : Parent.BackColor; fore = IconOnly && !IconPlain ? (h ? Ui.Danger : Ui.Soft) : Ui.Ink; break;
            case Kind.Add: back = h ? Ui.Tint : Parent.BackColor; fore = Ui.Accent; edge = Ui.Accent; break;
            default: back = h ? Ui.Tint : Ui.Card; fore = Ui.Ink; edge = Ui.Line; break;
        }
        if (!on)
        {
            fore = Ui.Faint;
            if (Kind == Kind.Primary || Kind == Kind.Alarm) back = Ui.Muted;
            else if (Kind == Kind.Night || Kind == Kind.Dawn) { back = Ui.NightLift; fore = Ui.NightSoft; }
            else if (edge != Color.Empty) edge = Ui.Muted;
        }
        RectangleF r = new RectangleF(0, 0, Width, Height);
        float rad = Ui.Px(Radius > 0 ? Radius : Kind == Kind.Add ? 14 : 10);
        if (down && on) r.Inflate(-Ui.K, -Ui.K);
        Ui.Fill(g, r, rad, back);
        if (edge != Color.Empty) Ui.Stroke(g, r, rad, edge, Math.Max(1, Ui.K), Kind == Kind.Add);
        if (Focused && ShowFocusCues) { r.Inflate(-3 * Ui.K, -3 * Ui.K); Ui.Stroke(g, r, rad - 3 * Ui.K, Kind == Kind.Primary || Kind == Kind.Alarm || Kind == Kind.Night ? Color.White : Ui.Ink, Ui.Px(2), false); }
        if (IconOnly) Ui.Icon1(g, Icon, Ui.Glyph(IconPlain ? 10F : 11.5F), ClientRectangle, fore, true);
        else Ui.IconText(g, Icon, Text, Font, 11.5F, ClientRectangle, fore);
    }
}

// 나란히 놓고 하나만 고르는 단추
class Seg : RadioButton
{
    public string Icon;
    public bool OnNight;
    bool hot;

    public Seg()
    {
        Appearance = Appearance.Button;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
    }

    protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Parent.BackColor);
        RectangleF r = new RectangleF(0, 0, Width, Height);
        Color fore;
        if (OnNight)
        {
            g.Clear(Ui.Night);
            Ui.Fill(g, new RectangleF(-Left, -Top, Parent.Width, Parent.Height), Parent.Height / 2F, Ui.NightLift);
            fore = Checked ? Ui.Night : hot ? Color.White : Ui.NightSoft;
            if (Checked) Ui.Fill(g, r, Height / 2F, Enabled ? Ui.Dawn : Ui.NightSoft);
        }
        else
        {
            fore = Checked ? Color.White : Ui.Soft;
            if (Checked) Ui.Fill(g, r, Ui.Px(8), Enabled ? Ui.Accent : Ui.Faint);
            else if (hot) Ui.Fill(g, r, Ui.Px(8), Ui.Tint);
        }
        if (Focused && ShowFocusCues) { r.Inflate(-3 * Ui.K, -3 * Ui.K); Ui.Stroke(g, r, OnNight ? Height / 2F : Ui.Px(6), fore, Ui.Px(2), false); }
        Ui.IconText(g, Icon, Text, Font, 11F, ClientRectangle, fore);
    }
}

// 눌러서 켜고 끄는 작은 단추 (요일, 오전과 오후)
class Chip : CheckBox
{
    public bool Plain;
    bool hot;

    public Chip()
    {
        Appearance = Appearance.Button;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
    }

    protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Parent.BackColor);
        RectangleF r = new RectangleF(0, 0, Width, Height);
        float rad = Plain ? Ui.Px(7) : Height / 2F;
        Color fore;
        if (Plain)
        {
            fore = Ui.Accent;
            Ui.Fill(g, r, rad, hot ? Ui.Muted : Ui.Tint);
        }
        else
        {
            fore = Checked ? Color.White : Ui.Soft;
            Ui.Fill(g, r, rad, Checked ? (hot ? Ui.AccentDeep : Ui.Accent) : hot ? Ui.Tint : Ui.Paper);
        }
        if (Focused && ShowFocusCues) { r.Inflate(-2 * Ui.K, -2 * Ui.K); Ui.Stroke(g, r, rad - 2 * Ui.K, fore, Ui.Px(2), false); }
        Ui.Text(g, Text, Font, ClientRectangle, fore, Ui.Center);
    }
}

// 켜고 끄는 스위치
class Switch : CheckBox
{
    public Switch()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Parent.BackColor);
        float w = Ui.Px(38), h = Ui.Px(22), y = (Height - h) / 2F, pad = Ui.Px(3), d = h - pad * 2;
        RectangleF r = new RectangleF(0, y, w, h);
        Ui.Fill(g, r, h / 2, !Enabled ? Ui.Muted : Checked ? Ui.Accent : Ui.Faint);
        Ui.Fill(g, new RectangleF(Checked ? w - pad - d : pad, y + pad, d, d), d / 2, Color.White);
        if (Focused && ShowFocusCues) Ui.Stroke(g, new RectangleF(0, 0, Width, Height), Ui.Px(8), Ui.Accent, Ui.Px(2), false);
        int x = (int)w + Ui.Px(10);
        Ui.Text(g, Text, Font, new Rectangle(x, 0, Width - x, Height), Enabled ? Ui.Ink : Ui.Faint, Ui.Middle);
    }
}

// 아이콘이 앞에 붙는 글. Icon2 가 있으면 두 덩어리로 나눠 그린다. (Text 에는 온전한 문장이 들어 있다)
class IconLabel : Label
{
    string icon;
    public string Icon { get { return icon; } set { if (icon != value) { icon = value; Invalidate(); } } }
    public string Icon2, Part1, Part2;
    public Color IconColor = Color.Empty, Icon2Color = Color.Empty;

    public IconLabel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        UseMnemonic = false;
        AutoSize = false;
    }

    void Piece(Graphics g, string glyph, string text, int x, int w, Color c)
    {
        Font f = Ui.Glyph(Font.Size / Ui.K * 0.75F * 1.15F);
        int iw = Ui.IconWide(f);
        Ui.Icon1(g, glyph, f, new Rectangle(x, 0, iw, Height), c, true);
        x += iw + Ui.Px(7);
        Ui.Text(g, text, Font, new Rectangle(x, 0, w - iw - Ui.Px(7), Height), ForeColor, Ui.Middle | TextFormatFlags.EndEllipsis);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Parent.BackColor);
        if (Text == "") return;
        if (Icon2 != null)
        {
            Piece(g, icon, Part1, 0, Width / 2, IconColor);
            Piece(g, Icon2, Part2, Width / 2 + Ui.Px(2), Width / 2 - Ui.Px(2), Icon2Color);
            return;
        }
        int x = 0;
        if (icon != null)
        {
            Font f = Ui.Glyph(Font.Size / Ui.K * 0.75F * 1.15F);
            int iw = Ui.IconWide(f), line = Ui.Px(Font.Size / Ui.K * 1.6F);
            Ui.Icon1(g, icon, f, new Rectangle(0, 0, iw, TextAlign == ContentAlignment.TopLeft ? line : Height), IconColor == Color.Empty ? ForeColor : IconColor, true);
            x = iw + Ui.Px(9);
        }
        if (Text.IndexOf('\n') >= 0)
        {
            // 두 줄을 가운데에 맞춰 쌓는다.
            string[] two = Text.Split('\n');
            int row = Ui.Px(Font.Size / Ui.K * 1.45F), top = (Height - row * two.Length) / 2;
            for (int i = 0; i < two.Length; i++) Ui.Text(g, two[i], Font, new Rectangle(x, top + i * row, Width - x, row), ForeColor, Ui.Middle);
            return;
        }
        if (TextAlign == ContentAlignment.TopLeft)
        {
            int row = Ui.Px(Font.Size / Ui.K * 1.6F);
            string[] all = Ui.Wrap(Text, Font, Width - x);
            for (int i = 0; i < all.Length; i++) Ui.Text(g, all[i], Font, new Rectangle(x, i * row, Width - x, row), ForeColor, Ui.Middle);
            return;
        }
        Ui.Text(g, Text, Font, new Rectangle(x, 0, Width - x, Height), ForeColor, Ui.Middle);
    }
}

// 모서리가 둥근 판
class RoundPanel : Panel
{
    public float Radius = 18;
    public Color Edge = Color.Empty;

    public RoundPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Ui.Card;
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent.BackColor);
        RectangleF r = new RectangleF(0, 0, Width, Height);
        Ui.Fill(e.Graphics, r, Radius * Ui.K, BackColor);
        if (Edge != Color.Empty) Ui.Stroke(e.Graphics, r, Radius * Ui.K, Edge, Ui.Px(2), false);
    }
}

// 위아래 화살표. 누르고 있으면 계속 바뀐다.
class Stepper : Control
{
    public Action<int> Step;
    readonly System.Windows.Forms.Timer repeat = new System.Windows.Forms.Timer();
    int dir, hot;

    public Stepper()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        Cursor = Cursors.Hand;
        repeat.Tick += delegate { repeat.Interval = 90; if (dir != 0) Step(dir); };
    }

    protected override void Dispose(bool disposing) { if (disposing) repeat.Dispose(); base.Dispose(disposing); }
    int At(int y) { return y < Height / 2 ? 1 : -1; }
    protected override void OnMouseMove(MouseEventArgs e) { if (hot != At(e.Y)) { hot = At(e.Y); Invalidate(); } base.OnMouseMove(e); }
    protected override void OnMouseLeave(EventArgs e) { hot = 0; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        dir = At(e.Y); Step(dir);
        repeat.Interval = 400; repeat.Start();
    }
    protected override void OnMouseUp(MouseEventArgs e) { dir = 0; repeat.Stop(); base.OnMouseUp(e); }
    protected override void OnMouseCaptureChanged(EventArgs e) { dir = 0; repeat.Stop(); base.OnMouseCaptureChanged(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Parent.BackColor);
        int half = Height / 2;
        if (hot != 0 && Enabled) Ui.Fill(g, new RectangleF(0, hot > 0 ? 0 : half, Width, half), Ui.Px(5), Ui.Muted);
        Font f = Ui.Glyph(Math.Min(9F, half / Ui.K * 0.42F));
        Color c = Enabled ? Ui.Soft : Ui.Faint;
        Ui.Icon1(g, Ui.Up, f, new Rectangle(0, 0, Width, half), hot > 0 && Enabled ? Ui.Accent : c, true);
        Ui.Icon1(g, Ui.Down, f, new Rectangle(0, half, Width, half), hot < 0 && Enabled ? Ui.Accent : c, true);
    }
}

// 시각 한 칸: 오전과 오후, 시, 분. 큰 것과 작은 것이 같은 규칙으로 움직인다.
class TimeField : RoundPanel
{
    readonly bool large;
    readonly Chip half = new Chip();
    readonly Seg am = new Seg();
    readonly Seg pm = new Seg();
    readonly WrapUpDown hour = new WrapUpDown(1, 12);
    readonly WrapUpDown minute = new WrapUpDown(0, 59);
    readonly List<Stepper> steppers = new List<Stepper>();
    WrapUpDown current;
    bool quiet;
    public event EventHandler Changed;

    public TimeField(bool large, string name)
    {
        this.large = large;
        Radius = large ? 14 : 9;
        BackColor = Ui.Paper;
        current = hour;
        if (large)
        {
            Size = new Size(428, 60);
            Half(am, "오전", 8, 0);
            Half(pm, "오후", 72, 1);
            Number(hour, 0, 23, 152, 76, name + " 시", 2);
            Arrows(230, 8, 28, 44, hour);
            Ui.AddLabel(this, null, ":", 268, 4, 16, 48, Ui.Bold(22F), Ui.Soft).TextAlign = ContentAlignment.MiddleCenter;
            Number(minute, 0, 59, 288, 76, name + " 분", 3);
            Arrows(366, 8, 28, 44, minute);
        }
        else
        {
            Size = new Size(142, 36);
            half.Plain = true;
            half.Font = Ui.Medium(9.5F);
            half.Text = "오전";
            half.AccessibleName = name + " 오전 오후";
            half.SetBounds(5, 5, 42, 26);
            half.TabIndex = 0;
            half.CheckedChanged += delegate { half.Text = half.Checked ? "오후" : "오전"; Notify(); };
            Controls.Add(half);
            Number(hour, 0, 23, 52, 27, name + " 시", 1);
            Ui.AddLabel(this, null, ":", 81, 3, 6, 29, Ui.Medium(11F), Ui.Soft).TextAlign = ContentAlignment.MiddleCenter;
            Number(minute, 0, 59, 88, 27, name + " 분", 2);
            Arrows(119, 4, 19, 28, null);
        }
        minute.Increment = 5;
        hour.TextChanged += delegate { Notify(); };
        minute.TextChanged += delegate { Notify(); };
        minute.ValueChanged += delegate { Notify(); };
        hour.ValueChanged += delegate
        {
            // 22처럼 24시간제로 적으면 오후 10으로, 0은 오전 12로 바꾼다.
            if (hour.Value > 12) { Pm = true; hour.Value -= 12; return; }
            if (hour.Value == 0) { Pm = false; hour.Value = 12; return; }
            Notify();
        };
    }

    bool Pm
    {
        get { return large ? pm.Checked : half.Checked; }
        set { if (large) { if (value) pm.Checked = true; else am.Checked = true; } else half.Checked = value; }
    }

    void Half(Seg s, string text, int x, int tab)
    {
        s.Text = text;
        s.Font = Ui.Medium(10.5F);
        s.SetBounds(x, 8, 62, 44);
        s.TabIndex = tab;
        s.CheckedChanged += delegate { if (s == pm) Notify(); };
        Controls.Add(s);
    }

    void Number(WrapUpDown n, int min, int max, int x, int w, string name, int tab)
    {
        n.Font = large ? Ui.Bold(24F) : Ui.Medium(11F);
        n.BorderStyle = BorderStyle.None;
        n.BackColor = BackColor;
        n.ForeColor = Ui.Ink;
        n.Minimum = min; n.Maximum = max;
        n.TextAlign = HorizontalAlignment.Center;
        n.AccessibleName = name;
        NumBox box = new NumBox(n, BackColor);
        box.SetBounds(x, large ? 4 : 3, w, large ? 52 : 30);
        box.TabIndex = tab;
        Controls.Add(box);
        n.Enter += delegate { current = n; n.Select(0, n.Text.Length); Edge = Ui.Accent; Invalidate(); };
        n.Leave += delegate { Edge = Color.Empty; Invalidate(); };
    }

    void Arrows(int x, int y, int w, int h, WrapUpDown target)
    {
        Stepper s = new Stepper();
        s.SetBounds(x, y, w, h);
        s.Step = delegate(int d)
        {
            WrapUpDown n = target ?? current;
            n.Focus();
            if (d > 0) n.UpButton(); else n.DownButton();
        };
        steppers.Add(s);
        Controls.Add(s);
    }

    void Notify() { if (!quiet && Changed != null) Changed(this, EventArgs.Empty); }

    // 입력만 하고 엔터를 누르지 않은 숫자를 확정한다. 값을 읽으면 확정된다.
    public void Commit() { decimal h = hour.Value, m = minute.Value; }

    // 입력 중이어도 지금 보이는 값을 자정부터 몇 분인지로 돌려준다.
    public int Peek()
    {
        int h = hour.Peek();
        if (h >= 1 && h <= 12) h = h % 12 + (Pm ? 12 : 0);
        return h * 60 + minute.Peek();
    }

    public void Set(int minutes)
    {
        quiet = true;
        Commit();
        int h = minutes / 60;
        hour.Value = h % 12 == 0 ? 12 : h % 12;
        minute.Value = minutes % 60;
        Pm = h >= 12;
        quiet = false;
    }
}

// 날짜 한 칸: 앞뒤로 넘기거나, 가운데를 눌러 달력에서 고른다.
class DayField : RoundPanel
{
    readonly FlatBtn prev = new FlatBtn();
    readonly FlatBtn next = new FlatBtn();
    readonly FlatBtn open = new FlatBtn();
    DateTime day;
    public event EventHandler Changed;

    public DayField(string name, DateTime initial)
    {
        Size = new Size(428, 42);
        Radius = 14;
        BackColor = Ui.Paper;
        day = initial.Date;
        Ui.AddButton(this, prev, Ui.Left1, "하루 전", 4, 4, 40, 34, Kind.Ghost, 0);
        Ui.AddButton(this, open, Ui.Calendar, "", 48, 4, 332, 34, Kind.Ghost, 1);
        Ui.AddButton(this, next, Ui.Right1, "하루 뒤", 384, 4, 40, 34, Kind.Ghost, 2);
        prev.IconOnly = next.IconOnly = true;
        prev.IconPlain = next.IconPlain = true;
        open.AccessibleName = name + " 날짜";
        prev.Click += delegate { Go(day.AddDays(-1)); };
        next.Click += delegate { Go(day.AddDays(1)); };
        open.Click += delegate { Popup(); };
        Show1();
    }

    public DateTime Day { get { return day; } }

    void Go(DateTime d)
    {
        if (d < DateTime.Today) d = DateTime.Today;
        if (d == day) return;
        day = d;
        Show1();
        if (Changed != null) Changed(this, EventArgs.Empty);
    }

    // 날이 바뀌면 "오늘" 같은 글자도 따라 바뀐다.
    public void Show1()
    {
        string t = Ui.LongDay(day);
        if (open.Text != t) { open.Text = t; open.Invalidate(); }
        bool back = Enabled && day > DateTime.Today;
        if (prev.Enabled != back) prev.Enabled = back;
    }

    void Popup()
    {
        MonthCalendar c = new MonthCalendar();
        c.MaxSelectionCount = 1;
        c.MinDate = DateTime.Today < day ? DateTime.Today : day;
        c.SetDate(day);
        ToolStripControlHost host = new ToolStripControlHost(c);
        host.Margin = Padding.Empty;
        ToolStripDropDown drop = new ToolStripDropDown();
        drop.Padding = new Padding(1);
        drop.Items.Add(host);
        c.DateSelected += delegate(object s, DateRangeEventArgs e) { Go(e.Start.Date); drop.Close(); };
        drop.Closed += delegate { BeginInvoke(new Action(drop.Dispose)); };
        drop.Show(open, new Point(0, open.Height + Ui.Px(4)));
        c.Focus();
    }
}

// 절전 방식을 묻는 창
class AskForm : Form
{
    public AskForm()
    {
        SuspendLayout();
        Ui.Setup(this, 520, 276, Ui.Card);
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        IconLabel title = Ui.AddLabel(this, Ui.Moon, "절전하는 동안 자리 비움 모드를 끌까요?", 28, 24, 464, 34, Ui.Bold(14F), Ui.Ink);
        title.TextAlign = ContentAlignment.MiddleLeft;
        title.IconColor = Ui.Accent;
        Ui.AddLabel(this, null, "원격 접속 같은 프로그램이 컴퓨터를 켜 두라고 요청하면, 절전 시각이 되어도 실제로는 잠들지 않아요.", 28, 72, 464, 50, Ui.Body(10F), Ui.Soft);
        Ui.AddLabel(this, null, "끄면 확실히 절전하고, 깨어나면 원래대로 되돌려요. 원격 접속은 절전과 함께 끊겨요.", 28, 130, 464, 50, Ui.Body(10F), Ui.Soft);
        FlatBtn yes = new FlatBtn(), no = new FlatBtn(), cancel = new FlatBtn();
        Ui.AddButton(this, yes, Ui.Check, "예, 끄고 절전", 28, 202, 190, 48, Kind.Primary, 0);
        Ui.AddButton(this, no, null, "아니요, 그대로", 230, 202, 152, 48, Kind.Quiet, 1);
        Ui.AddButton(this, cancel, null, "취소", 394, 202, 98, 48, Kind.Quiet, 2);
        yes.DialogResult = DialogResult.Yes;
        no.DialogResult = DialogResult.No;
        cancel.DialogResult = DialogResult.Cancel;
        AcceptButton = yes;
        CancelButton = cancel;
        ResumeLayout(false);
        Ui.ScaleOnce(this);
    }
}

// 날짜와 시각을 고르는 한 판. 절전과 켜기가 같은 것을 쓴다.
class TimePanel : RoundPanel
{
    readonly DayField date;
    readonly TimeField time;
    readonly IconLabel summary;
    readonly string verb;
    public event EventHandler Changed;

    public TimePanel(string icon, string title, string verb, DateTime initial)
    {
        this.verb = verb;
        Size = new Size(484, 392);
        IconLabel head = Ui.AddLabel(this, icon, title, 28, 16, 428, 34, Ui.Bold(15F), Ui.Ink);
        head.TextAlign = ContentAlignment.MiddleLeft;
        head.IconColor = Ui.Accent;
        date = new DayField(title, initial);
        date.Location = new Point(28, 58);
        date.TabIndex = 0;
        Controls.Add(date);
        time = new TimeField(true, title);
        time.Location = new Point(28, 108);
        time.TabIndex = 1;
        Controls.Add(time);
        time.Set(initial.Hour * 60 + initial.Minute);
        summary = Ui.AddLabel(this, null, "", 28, 174, 428, 28, Ui.Bold(11F), Ui.Accent);
        summary.TextAlign = ContentAlignment.MiddleLeft;
        date.Changed += delegate { Notify(); };
        time.Changed += delegate { Notify(); };
    }

    void Notify() { if (Changed != null) Changed(this, EventArgs.Empty); }
    public void Commit() { time.Commit(); }
    public DateTime Chosen() { return date.Day.AddMinutes(time.Peek()); }
    public bool Ok { get { return Chosen() >= DateTime.Now.AddMinutes(2); } }

    public bool ShowSummary()
    {
        bool ok = Ok;
        DateTime t = Chosen();
        date.Show1();
        summary.Icon = ok ? Ui.Clock : Ui.Warn;
        summary.Text = ok ? Ui.Nice(t) + "에 " + verb + " (" + Ui.Left(t) + " 뒤)" : "지금부터 2분 뒤 이후의 시각을 골라 주세요.";
        summary.ForeColor = ok ? Ui.Accent : Ui.Danger;
        return ok;
    }

    public void SetOn(bool on)
    {
        date.Enabled = time.Enabled = on;
        date.Show1();
    }
}

// 창 맨 위: 다음 차례와, 하루 24시간 띠
class Header : Panel
{
    string icon = "", title = "", sub = "";
    List<Span> awake = new List<Span>();
    DateTime? wakeAt, sleepAt;
    int minute = -1;
    // 오른쪽 위 단추들과 겹치지 않는 글자 폭(100% 기준)
    public const int TextWidth = 470;

    public Header()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Ui.Night;
    }

    public void Put(string icon, string title, string sub, List<Span> awake, DateTime? wakeAt, DateTime? sleepAt)
    {
        int now = DateTime.Now.Hour * 60 + DateTime.Now.Minute;
        bool same = icon == this.icon && title == this.title && sub == this.sub && now == minute
            && wakeAt == this.wakeAt && sleepAt == this.sleepAt && awake.Count == this.awake.Count;
        for (int i = 0; same && i < awake.Count; i++) same = awake[i].Start == this.awake[i].Start && awake[i].End == this.awake[i].End;
        if (same) return;
        this.icon = icon; this.title = title; this.sub = sub; this.awake = awake;
        this.wakeAt = wakeAt; this.sleepAt = sleepAt; minute = now;
        AccessibleName = title + ". " + sub;
        Invalidate();
    }

    static float At(DateTime t, float x, float w) { return x + w * (float)((t - DateTime.Today).TotalHours / 24); }

    void Mark(Graphics g, DateTime? t, string glyph, Color c, float x, float w, int y)
    {
        if (t == null || t.Value.Date != DateTime.Today) return;
        int px = (int)At(t.Value, x, w), s = Ui.Px(20);
        Ui.Icon1(g, glyph, Ui.Glyph(10F), new Rectangle(px - s / 2, y - Ui.Px(22), s, s), c, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(BackColor);
        Ui.Icon1(g, icon, Ui.Glyph(25F), new Rectangle(Ui.Px(28), Ui.Px(14), Ui.Px(40), Ui.Px(52)), Ui.Dawn, false);
        Ui.Text(g, title, Ui.Bold(18F), new Rectangle(Ui.Px(80), Ui.Px(8), Ui.Px(TextWidth), Ui.Px(38)), Color.White, Ui.Middle);
        Ui.Text(g, sub, Ui.Body(10F), new Rectangle(Ui.Px(80), Ui.Px(44), Ui.Px(TextWidth), Ui.Px(24)), Ui.NightSoft, Ui.Middle);

        float x = Ui.Px(28), w = Width - Ui.Px(56), y = Ui.Px(98), h = Ui.Px(14);
        Ui.Fill(g, new RectangleF(x, y, w, h), h / 2, Ui.NightLift);
        DateTime now = DateTime.Now, day = DateTime.Today;
        using (GraphicsPath clip = Ui.Round(new RectangleF(x, y, w, h), h / 2))
        {
            g.SetClip(clip);
            foreach (Span s in awake)
            {
                DateTime a = s.Start < day ? day : s.Start, b = s.End > day.AddDays(1) ? day.AddDays(1) : s.End;
                if (b <= a) continue;
                float l = At(a, x, w), r = At(b, x, w);
                // 이미 지난 시간대는 빛을 낮춘다.
                Ui.Fill(g, new RectangleF(l, y, Math.Max(r - l, Ui.Px(4)), h), Ui.Px(4), s.End <= now ? Color.FromArgb(138, 121, 86) : Ui.Dawn);
            }
            g.ResetClip();
        }
        Mark(g, wakeAt, Ui.Sun, Ui.Dawn, x, w, (int)y);
        Mark(g, sleepAt, Ui.Moon, Ui.NightSoft, x, w, (int)y);
        float n = At(now, x, w), k = Ui.Px(8);
        Ui.Fill(g, new RectangleF(n - Ui.Px(4), y - Ui.Px(8), Ui.Px(8), h + Ui.Px(16)), Ui.Px(4), Ui.Night);
        Ui.Fill(g, new RectangleF(n - Ui.Px(1.5F), y - Ui.Px(6), Ui.Px(3), h + Ui.Px(12)), Ui.Px(1.5F), Color.White);
        string[] names = { "자정", "오전 6시", "정오", "오후 6시", "자정" };
        Font f = Ui.Body(8.5F);
        for (int i = 0; i < 5; i++)
        {
            int tw = Ui.Wide(names[i], f), tx = (int)(x + w * i / 4) - (i == 0 ? 0 : i == 4 ? tw : tw / 2);
            Ui.Text(g, names[i], f, new Rectangle(tx, Ui.Px(120), tw + 2, Ui.Px(20)), Ui.NightSoft, Ui.Middle);
        }
    }
}

// 남은 시간을 보여 주는 고리
class Ring : Control
{
    public float Part = 1;
    public string Glyph = Ui.Moon;

    public Ring()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Parent.BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float t = Ui.Px(6);
        RectangleF r = new RectangleF(t / 2, t / 2, Width - t, Height - t);
        using (Pen back = new Pen(Ui.NightLift, t)) g.DrawEllipse(back, r);
        using (Pen pen = new Pen(Ui.Dawn, t))
        {
            pen.StartCap = pen.EndCap = LineCap.Round;
            if (Part > 0.004F) g.DrawArc(pen, r, -90, 360 * Math.Min(1, Part));
        }
        Ui.Icon1(g, Glyph, Ui.Glyph(24F), ClientRectangle, Ui.Dawn, true);
    }
}

// 깨어 있을 시간 한 줄. 요일(월요일이 0번 비트)과 시작, 끝(자정부터 몇 분)
class Slot
{
    public int Days, Start, End;
    public bool Overnight { get { return End <= Start; } }
    public int Length { get { return End > Start ? End - Start : End + 1440 - Start; } }
}

struct Span
{
    public DateTime Start, End;
}

// 매주 되풀이되는 루틴. 시각 계산은 모두 여기서 한다.
class RoutineData
{
    public const int MaxSlots = 6;
    const int Week = 7 * 1440;
    const string DayNames = "월화수목금토일";

    public bool Enabled, Bypass;
    public readonly List<Slot> Slots = new List<Slot>();

    static string FilePath
    {
        get
        {
            string dir = Booking.DataDir;
#if TEST
            return Path.Combine(dir, "routine-test.txt");
#else
            return Path.Combine(dir, "routine.txt");
#endif
        }
    }

    public static bool Exists { get { return File.Exists(FilePath); } }

    // 파일이 없거나 깨졌으면 null
    public static RoutineData Load()
    {
        try
        {
            string[] lines = File.ReadAllLines(FilePath);
            string[] head = lines[0].Split('|');
            if (head.Length != 3 || head[0] != "v1") return null;
            RoutineData data = new RoutineData();
            data.Enabled = head[1] == "1";
            data.Bypass = head[2] == "1";
            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].Trim() == "") continue;
                string[] p = lines[i].Split('|');
                Slot s = new Slot();
                s.Days = int.Parse(p[0], CultureInfo.InvariantCulture);
                s.Start = int.Parse(p[1], CultureInfo.InvariantCulture);
                s.End = int.Parse(p[2], CultureInfo.InvariantCulture);
                if (s.Days < 1 || s.Days > 127 || s.Start < 0 || s.Start > 1439 || s.End < 0 || s.End > 1439) return null;
                data.Slots.Add(s);
            }
            return data.Slots.Count >= 1 && data.Slots.Count <= MaxSlots ? data : null;
        }
        catch (Exception) { return null; }
    }

    // 쓰는 도중에 꺼져도 반쪽 파일이 남지 않게, 새로 쓴 뒤 바꿔치기한다.
    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
        StringBuilder b = new StringBuilder();
        b.AppendLine("v1|" + (Enabled ? "1" : "0") + "|" + (Bypass ? "1" : "0"));
        foreach (Slot s in Slots) b.AppendLine(s.Days + "|" + s.Start + "|" + s.End);
        string temp = FilePath + ".new";
        File.WriteAllText(temp, b.ToString());
        if (File.Exists(FilePath)) File.Replace(temp, FilePath, null);
        else File.Move(temp, FilePath);
    }

    static string Clock(int m) { return DateTime.Today.AddMinutes(m).ToString("tt h:mm", new CultureInfo("ko-KR")); }

    // 문제가 있으면 이유를, 없으면 null 을 돌려준다.
    public string Check()
    {
        if (Slots.Count == 0) return "시간대를 하나 이상 추가해 주세요.";
        List<int[]> all = new List<int[]>();
        for (int i = 0; i < Slots.Count; i++)
        {
            Slot s = Slots[i];
            if (s.Days == 0) return (i + 1) + "번째 줄에서 요일을 하나 이상 골라 주세요.";
            if (s.Start == s.End) return (i + 1) + "번째 줄의 시작과 끝이 같아요.";
            if (s.Length < 5) return (i + 1) + "번째 줄이 너무 짧아요. 5분 이상으로 해 주세요.";
            for (int d = 0; d < 7; d++)
                if ((s.Days >> d & 1) == 1) all.Add(new int[] { d * 1440 + s.Start, d * 1440 + s.Start + s.Length, i, d });
        }
        all.Sort(delegate(int[] x, int[] y) { return x[0].CompareTo(y[0]); });
        for (int i = 0; i < all.Count && all.Count > 1; i++)
        {
            int[] a = all[i], b = all[(i + 1) % all.Count];
            int next = b[0] + (i + 1 == all.Count ? Week : 0);
            if (next - a[1] >= 5) continue;
            string where = DayNames[a[3]] + "요일 " + Clock(a[0] % 1440) + "에 시작하는 시간대와 " + DayNames[b[3]] + "요일 " + Clock(b[0] % 1440) + "에 시작하는 시간대가 ";
            return where + (next < a[1] ? "겹쳐요." : "너무 붙어 있어요. 5분 이상 띄워 주세요.");
        }
        return null;
    }

    // 어떤 날짜 앞뒤로 실제 일어날 시간대를 시작 순서대로 늘어놓는다.
    List<Span> Around(DateTime t)
    {
        List<Span> list = new List<Span>();
        for (int k = -2; k <= 8; k++)
        {
            DateTime day = t.Date.AddDays(k);
            int d = ((int)day.DayOfWeek + 6) % 7;
            foreach (Slot s in Slots)
            {
                if ((s.Days >> d & 1) == 0) continue;
                Span x = new Span();
                x.Start = day.AddMinutes(s.Start);
                x.End = x.Start.AddMinutes(s.Length);
                list.Add(x);
            }
        }
        list.Sort(delegate(Span x, Span y) { return x.Start.CompareTo(y.Start); });
        return list;
    }

    public DateTime? NextStart(DateTime t)
    {
        foreach (Span x in Around(t)) if (x.Start > t) return x.Start;
        return null;
    }

    public DateTime? NextEnd(DateTime t)
    {
        foreach (Span x in Around(t)) if (x.End > t) return x.End;
        return null;
    }

    public DateTime? EndOfCurrent(DateTime t)
    {
        foreach (Span x in Around(t)) if (x.Start <= t && t < x.End) return x.End;
        return null;
    }

    // 시간대마다 아직 끝나지 않은 가장 가까운 차례를, 빠른 순서로
    public List<Span> Upcoming(DateTime t)
    {
        List<Span> list = new List<Span>();
        foreach (Slot s in Slots)
        {
            RoutineData one = new RoutineData();
            one.Slots.Add(s);
            foreach (Span x in one.Around(t)) if (x.End > t) { list.Add(x); break; }
        }
        list.Sort(delegate(Span x, Span y) { return x.Start.CompareTo(y.Start); });
        return list;
    }

    // 그날에 걸쳐 있는 시간대
    public List<Span> OnDay(DateTime day)
    {
        List<Span> list = new List<Span>();
        foreach (Span x in Around(day)) if (x.End > day && x.Start < day.AddDays(1)) list.Add(x);
        return list;
    }

    public bool EndsNear(DateTime t, double minutes)
    {
        foreach (Span x in Around(t)) if (Math.Abs((x.End - t).TotalMinutes) <= minutes) return true;
        return false;
    }

    // 루틴 시작에 작업 스케줄러가 부른다. 시간대가 끝날 때까지 잠들지 않게 붙잡는다.
    public static int KeepAwake()
    {
        RoutineData data = Load();
        if (data == null || !data.Enabled) return 3;
        DateTime? end = data.EndOfCurrent(DateTime.Now);
        if (end == null) return 3;
        bool created;
        using (Mutex one = new Mutex(true, Booking.RoutineWake, out created))
        {
            if (!created) return 6;
            if (Native.SetThreadExecutionState(0x80000001) == 0) return 1;
            while (end != null && DateTime.Now < end)
            {
                Thread.Sleep(5000);
                RoutineData now = Load();
                // 잠깐 읽지 못한 것은 넘기고, 꺼졌거나 시간대가 바뀌면 바로 따른다.
                if (now == null) { if (!Exists) break; continue; }
                if (!now.Enabled) break;
                end = now.EndOfCurrent(DateTime.Now);
            }
        }
        return 0;
    }
}

// 루틴 한 줄: 요일 일곱 개, 시작, 끝, 지우기
class SlotRow : RoundPanel
{
    readonly Chip[] days = new Chip[7];
    readonly TimeField start = new TimeField(false, "시작");
    readonly TimeField end = new TimeField(false, "끝");
    readonly IconLabel note;
    public readonly FlatBtn Remove = new FlatBtn();
    public event EventHandler Changed;
    bool quiet;

    public SlotRow(ToolTip tips)
    {
        Size = new Size(680, 50);
        Radius = 14;
        string names = "월화수목금토일";
        for (int i = 0; i < 7; i++)
        {
            Chip c = new Chip();
            c.Text = names[i].ToString();
            c.AccessibleName = names[i] + "요일";
            c.Font = Ui.Medium(9.5F);
            c.SetBounds(12 + i * 32, 10, 30, 30);
            c.TabIndex = i;
            c.CheckedChanged += delegate { Notify(); };
            days[i] = c;
            Controls.Add(c);
        }
        start.Location = new Point(246, 7);
        start.TabIndex = 7;
        start.Changed += delegate { Notify(); };
        Controls.Add(start);
        Ui.AddLabel(this, null, "~", 390, 6, 16, 36, Ui.Body(11F), Ui.Soft).TextAlign = ContentAlignment.MiddleLeft;
        end.Location = new Point(406, 7);
        end.TabIndex = 8;
        end.Changed += delegate { Notify(); };
        Controls.Add(end);
        note = Ui.AddLabel(this, null, "", 560, 5, 80, 40, Ui.Body(8.5F), Ui.Soft);
        note.TextAlign = ContentAlignment.MiddleLeft;
        Ui.AddButton(this, Remove, Ui.Trash, "지우기", 638, 8, 34, 34, Kind.Ghost, 9);
        Remove.IconOnly = true;
        tips.SetToolTip(Remove, "이 시간대 지우기");
    }

    void Notify()
    {
        if (quiet) return;
        Slot s = Get();
        note.Text = s.Start == s.End ? "시작과 끝이\n같아요"
            : (s.Overnight ? "다음 날\n" : "") + (s.Length >= 60 ? (s.Length / 60) + "시간" : "") + (s.Length % 60 == 0 ? "" : (s.Length >= 60 ? " " : "") + (s.Length % 60) + "분");
        note.ForeColor = s.Start == s.End ? Ui.Danger : Ui.Soft;
        if (Changed != null) Changed(this, EventArgs.Empty);
    }

    public void Commit() { start.Commit(); end.Commit(); }

    public Slot Get()
    {
        Slot s = new Slot();
        for (int i = 0; i < 7; i++) if (days[i].Checked) s.Days |= 1 << i;
        s.Start = start.Peek();
        s.End = end.Peek();
        return s;
    }

    public void Put(Slot s)
    {
        quiet = true;
        for (int i = 0; i < 7; i++) days[i].Checked = (s.Days >> i & 1) == 1;
        start.Set(s.Start);
        end.Set(s.End);
        quiet = false;
        Notify();
    }
}

// "매주 루틴" 화면
class RoutinePage : Panel
{
    readonly SlotRow[] rows = new SlotRow[RoutineData.MaxSlots];
    readonly FlatBtn add = new FlatBtn();
    readonly FlatBtn save = new FlatBtn();
    readonly FlatBtn off = new FlatBtn();
    readonly IconLabel status;
    readonly IconLabel[] lines = new IconLabel[RoutineData.MaxSlots];
    readonly IconLabel message;
    readonly ToolTip tips = new ToolTip();
    int count;
    bool dirty, loading;
    DateTime shownDay;
    DateTime? nextWake, nextSleep;

    // 실제로 걸려 있는 루틴. 꺼져 있거나 온전하지 않으면 null
    public RoutineData Active;
    public DateTime? NextWake { get { return Active == null ? null : nextWake; } }
    public DateTime? NextSleep { get { return Active == null ? null : nextSleep; } }

    public RoutinePage()
    {
        Size = new Size(1044, 486);
        BackColor = Ui.Paper;
        Ui.AddLabel(this, null, "깨어 있을 시간", 28, 14, 400, 32, Ui.Bold(15F), Ui.Ink).TextAlign = ContentAlignment.MiddleLeft;
        Ui.AddLabel(this, null, "시작에 켜지고, 그동안 잠들지 않고, 끝나면 절전해요. 매주 되풀이돼요.", 28, 46, 680, 24, Ui.Body(10F), Ui.Soft).TextAlign = ContentAlignment.MiddleLeft;
        for (int i = 0; i < rows.Length; i++)
        {
            int index = i;
            rows[i] = new SlotRow(tips);
            rows[i].Location = new Point(28, 80 + i * 56);
            rows[i].TabIndex = i;
            rows[i].Visible = false;
            rows[i].Changed += delegate { if (!loading) { dirty = true; Preview(); } };
            rows[i].Remove.Click += delegate { RemoveAt(index); };
            Controls.Add(rows[i]);
        }
        Ui.AddButton(this, add, Ui.Plus, "시간대 추가", 28, 346, 680, 46, Kind.Add, 10);
        RoundPanel side = new RoundPanel();
        side.SetBounds(728, 18, 288, 398);
        side.TabIndex = 11;
        Controls.Add(side);
        status = Ui.AddLabel(side, Ui.Power, "", 22, 18, 248, 28, Ui.Bold(12F), Ui.Accent);
        status.TextAlign = ContentAlignment.TopLeft;
        for (int i = 0; i < lines.Length; i++)
        {
            lines[i] = Ui.AddLabel(side, null, "", 22, 56 + i * 36, 252, 32, Ui.Body(9F), Ui.Ink);
            lines[i].TextAlign = ContentAlignment.MiddleLeft;
        }
        Ui.AddButton(side, save, Ui.Save, "루틴 저장하고 켜기", 20, 286, 248, 48, Kind.Primary, 0);
        Ui.AddButton(side, off, Ui.Power, "루틴 끄기", 20, 342, 248, 40, Kind.Danger, 1);
        message = Ui.AddLabel(this, Ui.Info, "", 28, 430, 988, 48, Ui.Body(10F), Ui.Soft);

        add.Click += delegate
        {
            if (count >= rows.Length) return;
            Slot s = FreeSlot();
            count++;
            rows[count - 1].Put(s);
            dirty = true;
            ShowRows();
            Preview();
        };
        save.Click += delegate { Save(); };
        off.Click += delegate { TurnOff(); };
        LoadRows();
    }

    // 마지막 줄과 같은 요일에서, 그 줄이 끝난 한 시간 뒤부터 겹치지 않는 한 시간을 찾는다.
    Slot FreeSlot()
    {
        Slot last = rows[count - 1].Get();
        for (int i = 1; i <= 24; i++)
        {
            Slot s = new Slot();
            s.Days = last.Days;
            s.Start = (last.End + i * 60) % 1440;
            s.End = (s.Start + 60) % 1440;
            RoutineData data = Build();
            data.Slots.Add(s);
            if (data.Check() == null) return s;
        }
        // 빈 시간이 없으면 요일을 비워 두고 고르게 한다.
        Slot empty = new Slot();
        empty.Start = last.Start; empty.End = last.End;
        return empty;
    }

    public void Say(string text, bool error)
    {
        message.Icon = error ? Ui.Warn : Ui.Info;
        message.Text = text;
        message.ForeColor = error ? Ui.Danger : Ui.Soft;
    }

    void ShowRows()
    {
        for (int i = 0; i < rows.Length; i++) rows[i].Visible = i < count;
        rows[0].Remove.Enabled = count > 1;
        add.Enabled = add.Visible = count < rows.Length;
        PlaceAdd();
    }

    public void PlaceAdd() { if (count < rows.Length) add.Top = rows[count].Top + (rows[count].Height - add.Height) / 2; }

    void RemoveAt(int index)
    {
        if (count <= 1) return;
        loading = true;
        for (int i = index; i < count - 1; i++) rows[i].Put(rows[i + 1].Get());
        loading = false;
        count--;
        dirty = true;
        ShowRows();
        Preview();
    }

    void LoadRows()
    {
        loading = true;
        bool broken = RoutineData.Exists;
        RoutineData data = RoutineData.Load();
        if (data == null)
        {
            data = new RoutineData();
            Slot s = new Slot();
            s.Days = 31; s.Start = 7 * 60; s.End = 23 * 60;
            data.Slots.Add(s);
        }
        else broken = false;
        count = data.Slots.Count;
        for (int i = 0; i < count; i++) rows[i].Put(data.Slots[i]);
        ShowRows();
        loading = false;
        dirty = false;
        if (broken) Say("저장된 루틴을 읽지 못했어요. 시간대를 확인하고 다시 저장해 주세요.", true);
        else Say("하루에 여러 번 나눠 쓰려면 시간대를 추가하세요. 끝이 시작보다 이르면 다음 날까지예요.", false);
        ReadStatus();
    }

    RoutineData Build()
    {
        RoutineData data = new RoutineData();
        for (int i = 0; i < count; i++) data.Slots.Add(rows[i].Get());
        return data;
    }

    void Preview()
    {
        string error = Build().Check();
        save.Enabled = error == null;
        if (error != null) Say(error, true);
        else Say("바꾼 내용은 아직 저장되지 않았어요. 저장해야 적용돼요.", false);
    }

    // 실제 작업 스케줄러에 걸린 값을 읽어 보여 준다.
    public void ReadStatus()
    {
        try
        {
            foreach (IconLabel line in lines) { line.Text = ""; line.Icon2 = null; line.Invalidate(); }
            Active = null;
            status.Icon = Ui.Warn;
            shownDay = DateTime.Today;
            RoutineData data = RoutineData.Load();
            bool on = data != null && data.Enabled;
            nextWake = Scheduler.Current(Booking.RoutineWake);
            nextSleep = Scheduler.Current(Booking.RoutineSleep);
            off.Enabled = on || nextWake != null || nextSleep != null;
            if (!on && nextWake == null && nextSleep == null) { status.Text = "루틴: 꺼짐"; status.Icon = Ui.Power; status.ForeColor = Ui.Soft; }
            else if (!on || nextWake == null || nextSleep == null || !Scheduler.Matches(data, true) || !Scheduler.Matches(data, false))
            { status.Text = "루틴: 일부만 걸려 있어요"; status.ForeColor = Ui.Danger; lines[0].Text = "다시 저장하거나 꺼 주세요."; }
            else if (Scheduler.Moved(Booking.RoutineWake) || Scheduler.Moved(Booking.RoutineSleep))
            { status.Text = "루틴: 파일이 옮겨졌어요"; status.ForeColor = Ui.Danger; lines[0].Text = "다시 저장해야 동작해요."; }
            else
            {
                DateTime now = DateTime.Now;
                List<Span> list = data.Upcoming(now);
                Active = data;
                status.Icon = Ui.Check;
                status.Text = "루틴: 켜짐, 다음 차례";
                for (int i = 0; i < list.Count; i++)
                {
                    Span x = list[i];
                    string end = x.Start.Date == x.End.Date && x.Start > now ? Ui.Time(x.End) : Ui.Nice(x.End);
                    lines[i].Text = (x.Start > now ? Ui.Nice(x.Start) + " 켜기, " : "지금 깨어 있는 시간, ") + end + " 절전";
                    lines[i].Icon = Ui.Sun;
                    lines[i].IconColor = Ui.SunInk;
                    lines[i].Part1 = x.Start > now ? Ui.Nice(x.Start) : "지금 켜 두는 중";
                    lines[i].Part2 = end;
                    lines[i].Icon2Color = Ui.Accent;
                    lines[i].Icon2 = Ui.Moon;
                    lines[i].Invalidate();
                }
                status.ForeColor = Ui.Accent;
            }
        }
        catch (Exception e)
        {
            Active = null;
            status.Icon = Ui.Warn;
            status.Text = "루틴을 확인하지 못했어요";
            status.ForeColor = Ui.Danger;
            off.Enabled = true;
            Say(e.Message, true);
        }
    }

    public void Tick()
    {
        DateTime now = DateTime.Now;
        if (shownDay != now.Date || (nextWake != null && nextWake <= now) || (nextSleep != null && nextSleep <= now)) ReadStatus();
    }

    void Save()
    {
        for (int i = 0; i < count; i++) rows[i].Commit();
        RoutineData data = Build();
        string error = data.Check();
        if (error != null) { Say(error, true); return; }
        bool bypass;
        if (!Scheduler.WakeTimersAllowed())
        {
            Say("전원 옵션에서 \"절전 모드 해제 타이머 허용\"을 \"사용\"으로 바꿔야 깨울 수 있어요. 저장하지 않았어요.", true);
            return;
        }
        if (!Sleeper.AskAway(this, out bypass)) return;
        data.Bypass = bypass;
        data.Enabled = true;
        try
        {
            Scheduler.RegisterRoutine(data);
            data.Save();
        }
        catch (Exception e)
        {
            // 반쪽만 걸린 채 남지 않게 모두 끈다.
            string more = "";
            try { Off(); } catch (Exception x) { more = " 끄는 것도 실패했어요. " + x.Message; }
            ReadStatus();
            Say("저장하지 못해 루틴을 껐어요. " + e.Message + more, true);
            return;
        }
        dirty = false;
        ReadStatus();
        string extra = "";
        // 이미 깨어 있을 시간 안이면 지금부터 붙잡는다.
        DateTime? end = data.EndOfCurrent(DateTime.Now);
        if (end != null)
        {
            try { Scheduler.RunNow(Booking.RoutineWake); extra = "지금부터 " + Ui.Nice(end.Value) + "까지 잠들지 않게 해요. "; }
            catch (Exception) { extra = "지금 시간대의 잠들지 않게 하기는 시작하지 못했어요. "; }
        }
        Say("루틴을 저장하고 켰어요. " + extra + "로그아웃이나 시스템 종료를 하면 다시 로그인할 때까지 동작하지 않아요.", false);
    }

    void Off()
    {
        RoutineData data = RoutineData.Load();
        if (data != null && data.Enabled) { data.Enabled = false; data.Save(); }
        Scheduler.Cancel(Booking.RoutineSleep);
        Scheduler.Cancel(Booking.RoutineWake);
    }

    void TurnOff()
    {
        try
        {
            Off();
            ReadStatus();
            Say("루틴을 껐어요. 시간대는 남겨 두었으니 다시 저장하면 켜져요." + (dirty ? " 저장하지 않은 변경이 화면에 남아 있어요." : ""), false);
        }
        catch (Exception e) { ReadStatus(); Say("루틴을 끄지 못했어요. " + e.Message, true); }
    }
}

class MainForm : Form
{
    readonly TimePanel sleepTime;
    readonly TimePanel wakeTime;
    readonly FlatBtn sleepReserve = new FlatBtn();
    readonly FlatBtn sleepCancel = new FlatBtn();
    readonly FlatBtn wakeReserve = new FlatBtn();
    readonly FlatBtn wakeCancel = new FlatBtn();
    readonly FlatBtn sleepNow = new FlatBtn();
    readonly FlatBtn napNow = new FlatBtn();
    readonly Switch keep = new Switch();
    readonly RoundPanel keepBox = new RoundPanel();
    readonly WrapUpDown keepMinutes = new WrapUpDown(5, 1440);
    readonly Stepper keepStep = new Stepper();
    readonly IconLabel sleepStatus;
    readonly IconLabel wakeStatus;
    readonly IconLabel message;
    readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer();
    readonly Header header = new Header();
    readonly Panel once = new Panel();
    readonly RoutinePage routine = new RoutinePage();
    readonly Seg onceTab = new Seg();
    readonly Seg routineTab = new Seg();
    int countdown;
    DateTime? sleepAt, wakeAt;
    bool bypassAway;

    static DateTime NextAt(int hour)
    {
        DateTime t = DateTime.Today.AddHours(hour);
        return t < DateTime.Now.AddMinutes(2) ? t.AddDays(1) : t;
    }

    void Tab(Seg t, Control parent, string icon, string text, int x, int tab)
    {
        t.OnNight = true;
        t.Icon = icon;
        t.Text = text;
        t.Font = Ui.Medium(10.5F);
        t.SetBounds(x, 4, 140, 36);
        t.TabIndex = tab;
        parent.Controls.Add(t);
    }

    public MainForm()
    {
        SuspendLayout();
        Ui.Setup(this, 1044, 636, Ui.Paper);
        header.SetBounds(0, 0, 1044, 150);
        once.BackColor = Ui.Paper;
        once.SetBounds(0, 150, 1044, 486);
        routine.Location = new Point(0, 150);
        RoundPanel pill = new RoundPanel();
        pill.BackColor = Ui.NightLift;
        pill.Radius = 22;
        pill.SetBounds(728, 16, 288, 44);
        pill.TabIndex = 0;
        header.Controls.Add(pill);
        Tab(onceTab, pill, Ui.Calendar, "한 번 예약", 4, 0);
        Tab(routineTab, pill, Ui.Repeat, "매주 루틴", 144, 1);
        // 두 탭 어디서든 바로 재울 수 있게 맨 위에 둔다.
        napNow.Radius = 22;
        Ui.AddButton(header, napNow, Ui.Moon, "지금 절전", 592, 16, 124, 44, Kind.Night, 1);
        napNow.AccessibleName = "지금 바로 절전";
        pill.TabIndex = 2;
        header.TabIndex = 0;
        once.TabIndex = 2;
        routine.TabIndex = 3;
        Controls.Add(header);
        Controls.Add(once);
        Controls.Add(routine);
        routineTab.CheckedChanged += delegate
        {
            once.Visible = !routineTab.Checked;
            routine.Visible = routineTab.Checked;
        };
        bool openRoutine = RoutineData.Exists;
        onceTab.Checked = !openRoutine;
        routineTab.Checked = openRoutine;
        once.Visible = !openRoutine;
        routine.Visible = openRoutine;

        sleepTime = new TimePanel(Ui.Moon, "몇 시에 잠들까요?", "잠들어요", NextAt(23));
        wakeTime = new TimePanel(Ui.Sun, "몇 시에 깨울까요?", "깨어나요", NextAt(22));
        sleepTime.Location = new Point(28, 18);
        wakeTime.Location = new Point(532, 18);
        sleepTime.TabIndex = 0;
        wakeTime.TabIndex = 1;
        once.Controls.Add(sleepTime);
        once.Controls.Add(wakeTime);

        Ui.AddLabel(sleepTime, Ui.Info, "절전 1분 전에 알림창이 떠요. 거기서 멈출 수 있어요.", 28, 206, 428, 32, Ui.Body(9.5F), Ui.Soft).TextAlign = ContentAlignment.MiddleLeft;
        keep.SetBounds(28, 206, 306, 32);
        keep.Text = "깨어난 뒤 다시 잠들지 않게 하기";
        keep.Font = Ui.Body(10F);
        keep.Checked = true;
        keep.TabIndex = 4;
        wakeTime.Controls.Add(keep);
        keepBox.BackColor = Ui.Paper;
        keepBox.Radius = 9;
        keepBox.SetBounds(348, 205, 84, 34);
        keepBox.TabIndex = 5;
        wakeTime.Controls.Add(keepBox);
        keepMinutes.Minimum = 5;
        keepMinutes.Maximum = 1440;
        keepMinutes.Increment = 5;
        keepMinutes.Value = 60;
        keepMinutes.BorderStyle = BorderStyle.None;
        keepMinutes.BackColor = Ui.Paper;
        keepMinutes.Font = Ui.Medium(10.5F);
        keepMinutes.TextAlign = HorizontalAlignment.Center;
        keepMinutes.AccessibleName = "잠들지 않게 할 시간(분)";
        NumBox box = new NumBox(keepMinutes, Ui.Paper);
        box.SetBounds(6, 2, 50, 30);
        keepBox.Controls.Add(box);
        keepStep.SetBounds(60, 3, 20, 28);
        keepStep.Step = delegate(int d) { keepMinutes.Focus(); if (d > 0) keepMinutes.UpButton(); else keepMinutes.DownButton(); };
        keepBox.Controls.Add(keepStep);
        Ui.AddLabel(wakeTime, null, "분", 438, 206, 22, 32, Ui.Body(10F), Ui.Ink).TextAlign = ContentAlignment.MiddleLeft;

        Ui.AddButton(sleepTime, sleepReserve, Ui.Moon, "절전 예약", 28, 248, 256, 48, Kind.Primary, 5);
        Ui.AddButton(sleepTime, sleepCancel, Ui.Cross, "절전 예약 취소", 296, 248, 160, 48, Kind.Danger, 6);
        Ui.AddButton(wakeTime, wakeReserve, Ui.Sun, "켜기 예약", 28, 248, 256, 48, Kind.Primary, 6);
        Ui.AddButton(wakeTime, wakeCancel, Ui.Cross, "켜기 예약 취소", 296, 248, 160, 48, Kind.Danger, 7);

        sleepStatus = Ui.AddLabel(sleepTime, Ui.Moon, "", 28, 302, 428, 28, Ui.Medium(10.5F), Ui.Soft);
        wakeStatus = Ui.AddLabel(wakeTime, Ui.Sun, "", 28, 302, 428, 28, Ui.Medium(10.5F), Ui.Soft);
        sleepStatus.TextAlign = wakeStatus.TextAlign = ContentAlignment.MiddleLeft;

        Ui.AddButton(wakeTime, sleepNow, Ui.Moon, "켜기 예약하고 지금 절전", 28, 334, 428, 42, Kind.Quiet, 8);
        message = Ui.AddLabel(once, Ui.Info, "", 28, 430, 988, 48, Ui.Body(10F), Ui.Soft);

        sleepTime.Changed += delegate { RefreshAll(); };
        wakeTime.Changed += delegate { RefreshAll(); };
        keep.CheckedChanged += delegate { keepBox.Enabled = keep.Checked; };
        sleepReserve.Click += delegate { ReserveSleep(); };
        sleepCancel.Click += delegate { Cancel(Booking.Sleep, "절전"); };
        wakeReserve.Click += delegate { ReserveWake(); };
        wakeCancel.Click += delegate { Cancel(Booking.Wake, "켜기"); };
        napNow.Click += delegate { SleepRightNow(); };
        sleepNow.Click += delegate
        {
            if (countdown > 0) StopCountdown("절전을 멈췄어요. 켜기 예약은 그대로 있어요.");
            else if (wakeTime.Ok && Sleeper.AskAway(this, out bypassAway) && ReserveWake()) StartCountdown();
            else RefreshAll();
        };
        FormClosing += delegate { tick.Stop(); };
        tick.Interval = 1000;
        tick.Tick += delegate { OnTick(); };

        ResumeLayout(false);
        Ui.ScaleOnce(this);
        routine.PlaceAdd();
        Say("예약한 뒤에는 이 창을 닫아도 돼요. 시스템 종료나 로그아웃을 하면 예약이 동작하지 않고, 이 파일을 옮겨도 동작하지 않아요.", false);
        ReadStatus();
        RefreshAll();
        tick.Start();
    }

    void RefreshAll()
    {
        UpdateHeader();
        if (countdown > 0) return;
        sleepReserve.Enabled = sleepTime.ShowSummary();
        bool wakeOk = wakeTime.ShowSummary();
        wakeReserve.Enabled = wakeOk;
        sleepNow.Enabled = wakeOk;
    }

    void Say(string text, bool error)
    {
        message.Icon = error ? Ui.Warn : Ui.Info;
        message.Text = text;
        message.ForeColor = error ? Ui.Danger : Ui.Soft;
    }

    // 맨 위에 다음에 일어날 일과 오늘 하루를 보여 준다.
    void UpdateHeader()
    {
        DateTime now = DateTime.Now;
        DateTime? best = null;
        bool wake = false, weekly = false;
        DateTime?[] all = { sleepAt, wakeAt, routine.NextSleep, routine.NextWake };
        for (int i = 0; i < 4; i++)
        {
            if (all[i] == null || all[i] <= now || (best != null && best <= all[i])) continue;
            best = all[i]; wake = i % 2 == 1; weekly = i >= 2;
        }
        RoutineData data = routine.Active;
        List<Span> day = data == null ? new List<Span>() : data.OnDay(DateTime.Today);
        if (best == null)
            header.Put(Ui.Clock, "예약이 없어요", "아래에서 시각을 정하면 다음 차례가 여기에 보여요.", day, wakeAt, sleepAt);
        else
            header.Put(wake ? Ui.Sun : Ui.Moon, Ui.Nice(best.Value) + (wake ? "에 켜져요" : "에 잠들어요"),
                Ui.Left(best.Value) + " 남았어요. " + (weekly ? "매주 루틴이에요." : "한 번 예약이에요.") + (data != null && data.EndOfCurrent(now) != null ? " 지금은 깨어 있을 시간이에요." : ""),
                day, wakeAt, sleepAt);
    }

    void ReadOne(string booking, string name, Label label, Button cancel, out DateTime? at)
    {
        at = null;
        try
        {
            at = Scheduler.Current(booking);
            label.Text = name + " 예약: " + (at == null ? "없음" : Ui.Nice(at.Value));
            label.ForeColor = at == null ? Ui.Soft : Ui.Accent;
            cancel.Enabled = at != null;
        }
        catch (Exception e)
        {
            label.Text = name + " 예약을 확인하지 못했어요";
            label.ForeColor = Ui.Danger;
            cancel.Enabled = true;
            Say(e.Message, true);
        }
    }

    void ReadStatus()
    {
        ReadOne(Booking.Sleep, "절전", sleepStatus, sleepCancel, out sleepAt);
        ReadOne(Booking.Wake, "켜기", wakeStatus, wakeCancel, out wakeAt);
    }

    // 잠들자마자 깨어날 시각이면, 잠드는 도중에 깨우기가 지나가 버릴 수 있어 막는다.
    static bool TooClose(DateTime? sleep, DateTime? wake)
    {
        if (sleep == null || wake == null) return false;
        double gap = (wake.Value - sleep.Value).TotalMinutes;
        return gap >= 0 && gap < 5;
    }

    string Plan()
    {
        if (sleepAt != null && wakeAt != null && wakeAt > sleepAt)
            return Ui.Nice(sleepAt.Value) + "에 잠들고 " + Ui.Nice(wakeAt.Value) + "에 깨어나요. ";
        if (sleepAt != null && wakeAt != null)
            return "켜기 예약이 절전보다 먼저라서, " + Ui.Nice(sleepAt.Value) + "에 잠든 뒤에는 직접 깨워야 해요. ";
        if (sleepAt != null)
            return Ui.Nice(sleepAt.Value) + "에 잠들어요. 켜기 예약이 없어서 깨울 때는 직접 켜야 해요. ";
        if (wakeAt != null)
            return Ui.Nice(wakeAt.Value) + "에 깨어나요. 그 전에 절전 상태여야 해요. ";
        return "";
    }

    bool ReserveSleep()
    {
        sleepTime.Commit();
        DateTime t = sleepTime.Chosen();
        RefreshAll();
        if (!sleepTime.Ok) return false;
        try
        {
            ReadStatus();
            if (TooClose(t, wakeAt))
            {
                Say("켜기 예약이 " + Ui.Nice(wakeAt.Value) + "이라 너무 가까워요. 켜기 예약보다 5분 이상 먼저 잠들게 해 주세요. 예약하지 않았어요.", true);
                return false;
            }
            bool bypass;
            if (!Sleeper.AskAway(this, out bypass)) return false;
            if (!sleepTime.Ok) { RefreshAll(); return false; }
            Scheduler.RegisterSleep(t, bypass);
            ReadStatus();
            Say("절전을 예약했어요. " + Plan() + "이 창은 닫아도 되지만 로그아웃이나 시스템 종료는 안 돼요.", false);
            return true;
        }
        catch (Exception e) { ReadStatus(); Say("예약하지 못했어요. " + e.Message, true); return false; }
    }

    bool ReserveWake()
    {
        wakeTime.Commit();
        DateTime t = wakeTime.Chosen();
        RefreshAll();
        if (!wakeTime.Ok) return false;
        try
        {
            ReadStatus();
            if (TooClose(sleepAt, t))
            {
                Say("절전 예약이 " + Ui.Nice(sleepAt.Value) + "이라 너무 가까워요. 절전 예약보다 5분 이상 뒤에 깨우게 해 주세요. 예약하지 않았어요.", true);
                return false;
            }
            if (!Scheduler.WakeTimersAllowed())
            {
                Say("전원 옵션에서 \"절전 모드 해제 타이머 허용\"을 \"사용\"으로 바꿔야 깨울 수 있어요. 예약하지 않았어요.", true);
                return false;
            }
            Scheduler.RegisterWake(t, keep.Checked ? (int)keepMinutes.Value : 0);
            ReadStatus();
            Say("켜기를 예약했어요. " + Plan() + "이 창은 닫아도 되지만 로그아웃이나 시스템 종료는 안 돼요.", false);
            return true;
        }
        catch (Exception e) { ReadStatus(); Say("예약하지 못했어요. " + e.Message, true); return false; }
    }

    void Cancel(string booking, string name)
    {
        if (countdown > 0) StopCountdown("");
        try
        {
            Scheduler.Cancel(booking);
            ReadStatus();
            Say(name + " 예약을 취소했어요. " + Plan(), false);
        }
        catch (Exception e) { ReadStatus(); Say("취소하지 못했어요. " + e.Message, true); }
    }

    // 지금 보고 있는 탭에 알린다.
    void SayHere(string text, bool error)
    {
        if (routineTab.Checked) routine.Say(text, error); else Say(text, error);
    }

    // 예약 없이 바로 재운다. 5초 동안 멈출 수 있는 창을 띄운다.
    void SleepRightNow()
    {
        if (countdown > 0) return;
        try
        {
            DateTime? wake = Scheduler.NextWake();
            if (wake != null && wake < DateTime.Now.AddSeconds(60))
            {
                SayHere("곧 켜기 예약 시각(" + Ui.Nice(wake.Value) + ")이라 절전하지 않았어요.", true);
                return;
            }
        }
        catch (Exception e) { SayHere("켜기 예약을 확인하지 못해 절전하지 않았어요. " + e.Message, true); return; }
        bool bypass;
        if (!Sleeper.AskAway(this, out bypass)) return;
        bool created;
        Mutex one = new Mutex(true, Booking.Sleep + ".alert", out created);
        if (!created)
        {
            one.Close();
            SayHere("이미 절전 알림창이 떠 있어요. 그 창에서 멈추거나 바로 절전할 수 있어요.", true);
            return;
        }
        int code;
        string error;
        using (CountdownForm form = new CountdownForm(bypass, true))
        {
            // 결과만 보여 주는 동안에는 예약 알림을 막지 않는다.
            form.Finished = delegate { if (one != null) { one.Close(); one = null; } };
            form.ShowDialog(this);
            form.Finished();
            code = form.Code;
            error = form.Error;
        }
        ReadStatus();
        RefreshAll();
        if (code == 0) SayHere("절전했다가 깨어났어요.", false);
        else if (code == 1) SayHere(error, true);
        else if (code == 4) SayHere("절전을 멈췄어요.", false);
    }

    void SetInputs(bool on)
    {
        onceTab.Enabled = routineTab.Enabled = napNow.Enabled = on;
        sleepTime.SetOn(on);
        wakeTime.SetOn(on);
        keep.Enabled = on;
        keepBox.Enabled = on && keep.Checked;
        sleepReserve.Enabled = wakeReserve.Enabled = on;
        sleepNow.Kind = on ? Kind.Quiet : Kind.Alarm;
        sleepNow.Icon = on ? Ui.Moon : Ui.Pause;
        sleepNow.Invalidate();
    }

    void StartCountdown()
    {
        countdown = 10;
        SetInputs(false);
        sleepNow.Text = "10초 뒤 절전 (누르면 멈춤)";
        Say("곧 절전에 들어가요. 저장하지 않은 작업이 있으면 멈추고 저장하세요.", false);
        RefreshAll();
        tick.Stop(); tick.Start();
    }

    void StopCountdown(string text)
    {
        countdown = 0;
        SetInputs(true);
        sleepNow.Text = "켜기 예약하고 지금 절전";
        RefreshAll();
        if (text != "") Say(text, false);
    }

    void OnTick()
    {
        if (countdown == 0)
        {
            routine.Tick();
            RefreshAll();
            if ((sleepAt != null && sleepAt <= DateTime.Now) || (wakeAt != null && wakeAt <= DateTime.Now)) ReadStatus();
            return;
        }
        countdown--;
        if (countdown > 0) { sleepNow.Text = countdown + "초 뒤 절전 (누르면 멈춤)"; return; }
        StopCountdown("");
        ReadStatus();
        // 잠들기 직전에 켜기 예약이 정말 남아 있는지 한 번 더 본다.
        if (wakeAt == null || wakeAt < DateTime.Now.AddSeconds(60))
        {
            Say("켜기 예약을 확인하지 못해 절전에 들어가지 않았어요.", true);
            return;
        }
        tick.Stop();
        Say("절전에 들어가는 중이에요.", false);
        Update();
        string error = Sleeper.Go(bypassAway);
        ReadStatus();
        RefreshAll();
        Say(error ?? "절전했다가 깨어났어요.", error != null);
        tick.Start();
    }
}

// 예약한 절전 시각에 뜨는 알림창. 1분 뒤 절전하고, 그 전에 멈출 수 있다.
class CountdownForm : Form
{
#if TEST
    const int Total = 8;
#else
    const int Total = 60;
#endif
    readonly IconLabel title;
    readonly IconLabel detail;
    readonly FlatBtn stop = new FlatBtn();
    readonly FlatBtn now = new FlatBtn();
    readonly Ring ring = new Ring();
    readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer();
    readonly DateTime end;
    readonly bool bypassAway;
    readonly bool manual;
    readonly int total;
    public int Code = 4;
    public string Error;
    public Action Finished;

    // 예약 알림은 다른 창에서 글자를 치는 중에 포커스를 빼앗지 않는다. 직접 누른 경우는 바로 받는다.
    protected override bool ShowWithoutActivation { get { return !manual; } }

    public CountdownForm(bool bypassAway) : this(bypassAway, false) { }

    // manual: "지금 절전" 단추로 연 경우. 짧게 세고, Esc로 멈출 수 있다.
    public CountdownForm(bool bypassAway, bool manual)
    {
        this.bypassAway = bypassAway;
        this.manual = manual;
        total = manual ? 5 : Total;
        end = DateTime.Now.AddSeconds(total);
        SuspendLayout();
        Ui.Setup(this, 480, 224, Ui.Night);
        MinimizeBox = false;
        TopMost = true;
        ring.SetBounds(28, 26, 88, 88);
        Controls.Add(ring);
        title = Ui.AddLabel(this, null, "", 140, 20, 312, 36, Ui.Bold(16F), Color.White);
        title.TextAlign = ContentAlignment.MiddleLeft;
        detail = Ui.AddLabel(this, null, (manual ? "지금 바로 절전해요." : "예약한 절전 시각이에요.") + " 저장하지 않은 작업이 있으면 멈추고 저장하세요.", 140, 58, 312, 84, Ui.Body(10F), Ui.NightSoft);
        Ui.AddButton(this, stop, Ui.Pause, "멈추기", 28, 152, 244, 48, Kind.Dawn, 0);
        Ui.AddButton(this, now, Ui.Moon, "지금 절전", 284, 152, 168, 48, Kind.Night, 1);
        stop.Click += delegate { Close(); };
        if (manual) CancelButton = stop;
        now.Click += delegate { Sleep(); };
        tick.Interval = 250;
        tick.Tick += delegate { Show1(); };
        FormClosing += delegate { tick.Stop(); };
        ResumeLayout(false);
        Ui.ScaleOnce(this);
        Show1();
        tick.Start();
    }

    void Show1()
    {
        double left = (end - DateTime.Now).TotalSeconds;
        // 알림창이 떠 있는 동안 다른 이유로 잠들었다 깨어난 경우에는 뒤늦게 다시 재우지 않는다.
        if (left < -30) { Code = 5; Close(); return; }
        if (left <= 0) { Sleep(); return; }
        title.Text = (int)Math.Ceiling(left) + "초 뒤 절전해요";
        ring.Part = (float)(left / total);
        ring.Invalidate();
    }

    void Sleep()
    {
        tick.Stop();
        stop.Enabled = now.Enabled = false;
        string error;
        try
        {
            DateTime? wake = Scheduler.NextWake();
            error = wake != null && wake < DateTime.Now.AddSeconds(60)
                ? "곧 켜기 예약 시각(" + Ui.Nice(wake.Value) + ")이라 절전하지 않았어요."
                : null;
        }
        catch (Exception e) { error = "켜기 예약을 확인하지 못해 절전하지 않았어요. " + e.Message; }
        if (error == null)
        {
            title.Text = "절전에 들어가는 중이에요";
            Update();
            error = Sleeper.Go(bypassAway);
        }
        if (error == null) { Code = 0; Close(); return; }
        Code = 1;
        Error = error;
        if (Finished != null) Finished();
        title.Text = "절전하지 못했어요";
        title.ForeColor = Ui.Dawn;
        detail.Text = error;
        ring.Part = 0;
        ring.Glyph = Ui.Warn;
        ring.Invalidate();
        now.Visible = false;
        stop.Width = now.Right - stop.Left;
        stop.Icon = Ui.Cross;
        stop.Text = "닫기";
        stop.Enabled = true;
    }
}

static class Program
{
    const string Stamp = "yyyy-MM-ddTHH:mm:ss";

    // 1회 예약과 루틴이 같은 시각이어도 알림창은 하나만 띄운다.
    static int Alert(bool bypassAway)
    {
        bool created;
        Mutex one = new Mutex(true, Booking.Sleep + ".alert", out created);
        if (!created) { one.Close(); return 6; }
        CountdownForm form = new CountdownForm(bypassAway);
        // 결과만 보여 주는 동안에는 다음 알림을 막지 않는다.
        form.Finished = delegate { if (one != null) { one.Close(); one = null; } };
        Application.Run(form);
        form.Finished();
        return form.Code;
    }

    [STAThread]
    static int Main(string[] args)
    {
        // 지난번에 되돌리지 못한 설정이 있으면 먼저 되돌린다.
        bool restored = AwayMode.Restore();
        if (args.Length == 2 && args[0] == "--keep-awake")
        {
            int minutes;
            if (!int.TryParse(args[1], out minutes) || minutes < 0 || minutes > 1440) return 2;
            if (minutes == 0) return 0;
            if (Native.SetThreadExecutionState(0x80000001) == 0) return 1;
            Thread.Sleep(TimeSpan.FromMinutes(minutes));
            return 0;
        }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (args.Length == 1 && args[0] == "--routine-wake") return RoutineData.KeepAwake();
        if (args.Length == 1 && args[0] == "--routine-sleep")
        {
            RoutineData data = RoutineData.Load();
            // 꺼졌거나, 시간대가 끝나는 때가 아니면 재우지 않는다.
            if (data == null || !data.Enabled || !data.EndsNear(DateTime.Now, 2)) return 3;
            return Alert(data.Bypass);
        }
        if (args.Length == 3 && args[0] == "--sleep")
        {
            DateTime at;
            if (!DateTime.TryParseExact(args[1], Stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out at)) return 2;
            if (args[2] != "0" && args[2] != "1") return 2;
            // 예약 시각에서 2분 넘게 벗어났으면 뒤늦게 재우지 않는다.
            if (Math.Abs((DateTime.Now - at).TotalMinutes) > 2) return 3;
            return Alert(args[2] == "1");
        }
        if (args.Length != 0) return 2;
        if (!restored)
            MessageBox.Show("지난번에 끈 자리 비움 모드를 되돌리지 못했어요.", Ui.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        Application.Run(new MainForm());
        return 0;
    }
}
