using System.Numerics;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Timer = System.Windows.Forms.Timer;

static class Program
{
    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MandelbrotPerturbationForm());
    }
}

// ============================================================================
//  Mandelbrot Deep Zoom v7 — перутрбационная теория (perturbation theory)
//
//  Идея: вместо того чтобы считать z^2+c в координатах каждого пикселя (и упираться
//  в точность чисел), считаем ОДНУ референсную орбиту Zn в высокой точности на CPU
//  (BigInteger fixed-point), а для каждого пикселя — только маленькую дельту:
//
//        d_{n+1} = 2*Zn*dn + dn^2 + dc      (dc = смещение пикселя от центра)
//        z_n = Zn + dn
//
//  Дельта всегда мала (порядка кадра), поэтому ей хватает df64 на GPU на любой глубине.
//  Точность всего рендера = точность арифметики референса, а её мы держим BigInteger'ом.
//
//  ЭТАП 1: BigInteger-референс + df64-дельта -> глубина до ~1e-36 (потолок экспоненты float).
//  ЭТАП 2 (отдельно): floatexp на дельте -> снять и этот потолок (до 1e-300+).
//
//  Ребейзинг (Zhuoran): когда |z| < |d|, переустанавливаем d:=z, m:=0. Это и переиспользует
//  короткий референс, и автоматически давит глитчи — отдельной коррекции глитчей не нужно.
// ============================================================================

public class MandelbrotPerturbationForm : Form
{
    private IntPtr hDC;
    private IntPtr hRC;

    private uint program;
    private int uScaleMLoc;        // мантисса scale (df64 hi, lo)
    private int uScaleELoc;        // экспонента scale
    private int uScaleApproxLoc;   // приблизительный scale для косметики
    private int uDepthLoc;         // -log2(scale)
    private int uMaxIterLoc;
    private int uRefLenLoc;
    private int uTexWLoc;
    private int uResolutionLoc;
    private int uTimeLoc;
    private int uTransitionLoc;
    private int uRefTexLoc;

    // ===== Центр в высокой точности (источник истины) =====
    private BigInteger cxFP = 0;     // = real * 2^precBits
    private BigInteger cyFP = 0;
    private int precBits = 96;

    private double scale = 3.0;      // ширина кадра в комплексной плоскости
    private int maxIter = 900;

    private bool panning;
    private Point lastMouse;

    private readonly Timer timer;
    private readonly Stopwatch clock = Stopwatch.StartNew();

    private const int MinIterations = 256;
    private const int MaxIterations = 4096;   // == HARD_MAX_ITER в шейдере
    private const double DiveStartScale = 3.0;
    // floatexp на дельте снимает потолок float (~1e-38). Дно теперь — double-scale на CPU.
    private const double DiveEndScale = 1.0e-300;
    private const double FadePortion = 0.05;
    private const int RefTexWidth = 1024;

    private double flightSpeed = 1.0;
    private float transitionVisibility = 1.0f;
    private bool autoFlight = true;

    // ===== Референсная орбита (кэш) =====
    private uint refTex;
    private int refTexW = RefTexWidth;
    private int refTexH;
    private float[] refBuffer = new float[0];
    private int refLen;                      // сколько точек орбиты валидно
    private BigInteger lastRefCx, lastRefCy; // для какого центра посчитан кэш
    private int lastRefPrec = -1;
    private bool refDirty = true;

    // Цели автопилота как ДЕСЯТИЧНЫЕ СТРОКИ — можно вставлять сколь угодно длинные
    // координаты известных миниброотов для посадки на глубине. Сейчас — double-точность.
    private readonly (string tx, string ty, double seconds)[] dives =
    {
        ("-0.743643887037151",  "0.131825904205330",  30.0),  // долина морских коньков
        ("-0.101096363845622",  "0.956286510809141",  30.0),  // спиральный регион
        ("-1.250660000000000",  "0.020120000000000",  30.0),  // тонкая «игла»
        ("0.254987037514477",  "-0.000567979052847",  30.0),  // долина слонов
        ("-0.775683770000000",  "0.136467370000000",  30.0)    // точка Мизюревича
    };
    private int currentDive = -1;

    public MandelbrotPerturbationForm()
    {
        UpdateWindowTitle();
        ClientSize = new Size(800, 800);
        MinimumSize = new Size(640, 420);
        BackColor = Color.Black;
        KeyPreview = true;

        SetStyle(ControlStyles.UserPaint |
                 ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.Opaque, true);
        UpdateStyles();

        timer = new Timer { Interval = 16 };
        timer.Tick += (s, e) => Invalidate(false);
        timer.Start();

        MouseWheel += OnWheel;
        MouseDown += OnDown;
        MouseUp += OnUp;
        MouseMove += OnMove;
        KeyDown += OnKeyDown;
    }

    private void OnKeyDown(object s, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) Close();
        if (e.KeyCode == Keys.Space) autoFlight = !autoFlight;
        if (e.KeyCode == Keys.R) { autoFlight = true; currentDive = -1; clock.Restart(); }

        if (e.KeyCode == Keys.Add || e.KeyCode == Keys.Oemplus)
        { flightSpeed = Math.Min(6.0, flightSpeed * 1.25); UpdateWindowTitle(); }

        if (e.KeyCode == Keys.Subtract || e.KeyCode == Keys.OemMinus)
        { flightSpeed = Math.Max(0.15, flightSpeed / 1.25); UpdateWindowTitle(); }
    }

    private void UpdateWindowTitle()
    {
        Text = $"Mandelbrot Perturbation Deep Zoom v8 (floatexp) — Speed x{flightSpeed:0.00} — " +
               $"Space: autopilot, +/-: speed, R: restart, RMB: pan, Wheel: zoom, Esc: exit";
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        InitGL();
        LoadGLFunctions();
        InitShader();
        InitRefTexture();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        timer.Stop();
        DestroyGL();
        base.OnHandleDestroyed(e);
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_ERASEBKGND) { m.Result = (IntPtr)1; return; }
        base.WndProc(ref m);
    }

    // ===== Ввод =====

    private void OnWheel(object s, MouseEventArgs e)
    {
        autoFlight = false;

        double zoom = e.Delta > 0 ? 0.78 : 1.28;
        int w = Math.Max(1, ClientSize.Width);
        int h = Math.Max(1, ClientSize.Height);

        double oldScale = scale;
        scale = Math.Max(DiveEndScale, Math.Min(4.5, scale * zoom));

        // Держим точку под курсором на месте, центр обновляем В ВЫСОКОЙ ТОЧНОСТИ:
        // center += cursorOffset * (oldScale - newScale)
        double offX = (e.X - w / 2.0) / w;
        double offY = (e.Y - h / 2.0) / w;
        double dS = oldScale - scale;

        UpdatePrecision();
        cxFP += DoubleToFixed(offX * dS, precBits);
        cyFP += DoubleToFixed(offY * dS, precBits);

        refDirty = true;
        UpdateIterationBudget();
        Invalidate(false);
    }

    private void OnDown(object s, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right)
        {
            autoFlight = false;
            panning = true;
            lastMouse = e.Location;
            Cursor = Cursors.SizeAll;
        }
    }

    private void OnUp(object s, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right) { panning = false; Cursor = Cursors.Default; }
    }

    private void OnMove(object s, MouseEventArgs e)
    {
        if (!panning) return;

        int dx = e.X - lastMouse.X;
        int dy = e.Y - lastMouse.Y;
        lastMouse = e.Location;

        int w = Math.Max(1, ClientSize.Width);
        double px = scale / w;

        cxFP -= DoubleToFixed(dx * px, precBits);
        cyFP -= DoubleToFixed(dy * px, precBits);
        refDirty = true;
        Invalidate(false);
    }

    // ===== Точность / итерации =====

    private void UpdatePrecision()
    {
        // Бит точности должно хватать на глубину зума с запасом. Шаг — кратно 32,
        // чтобы не пересчитывать референс каждый кадр.
        int need = (int)Math.Ceiling((-Math.Log2(Math.Max(scale, 1e-300)) + 48.0) / 32.0) * 32;
        int newBits = Math.Max(96, need);
        if (newBits != precBits)
        {
            cxFP = RescaleFixed(cxFP, precBits, newBits);
            cyFP = RescaleFixed(cyFP, precBits, newBits);
            precBits = newBits;
            refDirty = true;
        }
    }

    private void UpdateIterationBudget()
    {
        double depth = Math.Log(DiveStartScale / Math.Max(scale, 1e-300));
        double target = 240.0 + 110.0 * Math.Max(0.0, depth);
        maxIter = (int)Math.Max(MinIterations, Math.Min(MaxIterations, target));
    }

    // ===== Автопилот =====

    private void UpdateFlight()
    {
        double totalTime = 0.0;
        for (int i = 0; i < dives.Length; i++) totalTime += Math.Max(1.0, dives[i].seconds);

        double t = PositiveModulo(clock.Elapsed.TotalSeconds * flightSpeed, totalTime);

        int diveIndex = 0;
        double diveStartTime = 0.0;
        for (int i = 0; i < dives.Length; i++)
        {
            double d = Math.Max(1.0, dives[i].seconds);
            if (t < diveStartTime + d) { diveIndex = i; break; }
            diveStartTime += d;
        }

        var dive = dives[diveIndex];
        double duration = Math.Max(1.0, dive.seconds);
        double local = Math.Max(0.0, Math.Min(1.0, (t - diveStartTime) / duration));

        // Логарифмически равномерное непрерывное погружение.
        scale = Math.Exp(Lerp(Math.Log(DiveStartScale), Math.Log(DiveEndScale), local));
        UpdatePrecision();

        // Центр стоит ровно на цели весь нырок (без «уплывания»). Парсим цель в текущей точности.
        BigInteger nx = ParseFixed(dive.tx, precBits);
        BigInteger ny = ParseFixed(dive.ty, precBits);
        if (nx != cxFP || ny != cyFP) { cxFP = nx; cyFP = ny; refDirty = true; }
        currentDive = diveIndex;

        double fadeIn = SmoothStep01(local / FadePortion);
        double fadeOut = 1.0 - SmoothStep01((local - (1.0 - FadePortion)) / FadePortion);
        transitionVisibility = (float)Math.Max(0.0, Math.Min(1.0, fadeIn * fadeOut));

        UpdateIterationBudget();
    }

    private double PositiveModulo(double v, double m) { double r = v % m; return r < 0.0 ? r + m : r; }
    private double SmoothStep01(double x) { x = Math.Max(0.0, Math.Min(1.0, x)); return x * x * (3.0 - 2.0 * x); }
    private double Lerp(double a, double b, double t) => a + (b - a) * t;

    // ===== Fixed-point на BigInteger =====

    // Десятичная строка -> fixed-point с округлением. Поддерживает любую длину дробной части.
    private static BigInteger ParseFixed(string s, int bits)
    {
        s = s.Trim();
        bool neg = false;
        if (s.StartsWith("-")) { neg = true; s = s.Substring(1); }
        else if (s.StartsWith("+")) s = s.Substring(1);

        int dot = s.IndexOf('.');
        string ip = dot < 0 ? s : s.Substring(0, dot);
        string fp = dot < 0 ? "" : s.Substring(dot + 1);
        if (ip.Length == 0) ip = "0";

        BigInteger num = BigInteger.Parse(ip + fp);
        BigInteger denom = BigInteger.Pow(10, fp.Length);
        BigInteger r = ((num << bits) + denom / 2) / denom;   // round(value * 2^bits)
        return neg ? -r : r;
    }

    // Маленькое double-смещение -> fixed-point (для ручного зума/пана).
    private static BigInteger DoubleToFixed(double d, int bits)
    {
        if (d == 0.0 || double.IsNaN(d) || double.IsInfinity(d)) return BigInteger.Zero;
        bool neg = d < 0.0;
        d = Math.Abs(d);

        int e = (int)Math.Floor(Math.Log2(d));
        double m = d / Math.Pow(2.0, e);                 // m в [1, 2)
        long mant = (long)(m * 4503599627370496.0);      // m * 2^52
        int shift = e - 52 + bits;

        BigInteger r = new BigInteger(mant);
        r = shift >= 0 ? (r << shift) : (r >> -shift);
        return neg ? -r : r;
    }

    private static BigInteger RescaleFixed(BigInteger v, int from, int to)
    {
        int d = to - from;
        return d >= 0 ? (v << d) : (v >> -d);
    }

    // fixed-point -> пара float (df64 hi/lo) для GPU. Значения орбиты ~O(1).
    private static void ToFF(BigInteger v, int bits, out float hi, out float lo)
    {
        if (v.IsZero) { hi = 0f; lo = 0f; return; }
        bool neg = v.Sign < 0;
        BigInteger a = neg ? -v : v;

        const int keep = 50;
        int sh = bits - keep;
        double r = sh > 0
            ? (double)(a >> sh) / 1125899906842624.0      // / 2^50
            : (double)a * Math.Pow(2.0, -bits);
        if (neg) r = -r;

        hi = (float)r;
        lo = (float)(r - (double)hi);
    }

    // ===== Референсная орбита =====

    private void RebuildReferenceIfNeeded()
    {
        if (!refDirty && precBits == lastRefPrec && cxFP == lastRefCx && cyFP == lastRefCy)
            return;

        int bits = precBits;
        BigInteger four = BigInteger.One << (2 * bits + 2);   // 4 в формате (real^2 * 2^(2bits))

        int need = MaxIterations;
        int texH = (need + refTexW - 1) / refTexW;
        if (refBuffer.Length < refTexW * texH * 4)
            refBuffer = new float[refTexW * texH * 4];

        BigInteger zr = 0, zi = 0;
        int n = 0;
        for (; n < need; n++)
        {
            ToFF(zr, bits, out float zrh, out float zrl);
            ToFF(zi, bits, out float zih, out float zil);
            int o = n * 4;
            refBuffer[o] = zrh; refBuffer[o + 1] = zrl;
            refBuffer[o + 2] = zih; refBuffer[o + 3] = zil;

            BigInteger zr2 = zr * zr;
            BigInteger zi2 = zi * zi;
            if (zr2 + zi2 > four) { n++; break; }    // референс вышел за радиус 2

            // Z = Z^2 + C  (fixed-point)
            BigInteger nr = ((zr2 - zi2) >> bits) + cxFP;
            BigInteger ni = (((zr * zi) << 1) >> bits) + cyFP;
            zr = nr; zi = ni;
        }
        refLen = n;

        // Догружаем хвост нулями, если орбита короче (на случай fetch за границей).
        for (int k = n; k < need; k++)
        {
            int o = k * 4;
            refBuffer[o] = 0f; refBuffer[o + 1] = 0f; refBuffer[o + 2] = 0f; refBuffer[o + 3] = 0f;
        }

        UploadReferenceTexture(texH);

        lastRefPrec = bits; lastRefCx = cxFP; lastRefCy = cyFP;
        refDirty = false;
    }

    private void InitRefTexture()
    {
        uint[] ids = new uint[1];
        glGenTextures(1, ids);
        refTex = ids[0];
        refTexH = 0;
        glBindTexture(GL_TEXTURE_2D, refTex);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, (int)GL_NEAREST);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, (int)GL_NEAREST);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, (int)GL_CLAMP_TO_EDGE);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, (int)GL_CLAMP_TO_EDGE);
    }

    private void UploadReferenceTexture(int texH)
    {
        GCHandle hb = GCHandle.Alloc(refBuffer, GCHandleType.Pinned);
        try
        {
            IntPtr ptr = hb.AddrOfPinnedObject();
            glBindTexture(GL_TEXTURE_2D, refTex);
            if (texH != refTexH)
            {
                glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA32F, refTexW, texH, 0, GL_RGBA, GL_FLOAT, ptr);
                refTexH = texH;
            }
            else
            {
                glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, refTexW, texH, GL_RGBA, GL_FLOAT, ptr);
            }
        }
        finally { hb.Free(); }
    }

    // ===== Рендер =====

    protected override void OnPaint(PaintEventArgs e)
    {
        if (hRC == IntPtr.Zero || program == 0) return;

        int w = ClientSize.Width;
        int h = ClientSize.Height;
        if (w <= 0 || h <= 0) return;

        wglMakeCurrent(hDC, hRC);

        if (autoFlight) UpdateFlight();

        RebuildReferenceIfNeeded();

        glViewport(0, 0, w, h);
        glClear(GL_COLOR_BUFFER_BIT);

        glUseProgram(program);

        // scale -> floatexp: mantissa (df64) * 2^exp. Это позволяет dc/дельте не упираться в float.
        int se;
        double sm;
        if (scale <= 0.0) { se = 0; sm = 0.0; }
        else { se = (int)Math.Floor(Math.Log2(scale)); sm = scale / Math.Pow(2.0, se); } // sm в [1,2)
        float smHi = (float)sm;
        float smLo = (float)(sm - (double)smHi);

        float depth = (float)(-Math.Log2(Math.Max(scale, 1e-300)));
        float approx = scale < 1e-30 ? 0f : (float)Math.Min(scale, 8.0);

        glUniform2f(uScaleMLoc, smHi, smLo);
        glUniform1f(uScaleELoc, se);
        glUniform1f(uScaleApproxLoc, approx);
        glUniform1f(uDepthLoc, depth);
        glUniform1i(uMaxIterLoc, maxIter);
        glUniform1i(uRefLenLoc, Math.Max(1, refLen));
        glUniform1i(uTexWLoc, refTexW);
        glUniform2f(uResolutionLoc, w, h);
        glUniform1f(uTimeLoc, (float)clock.Elapsed.TotalSeconds);
        glUniform1f(uTransitionLoc, transitionVisibility);

        glActiveTexture(GL_TEXTURE0);
        glBindTexture(GL_TEXTURE_2D, refTex);
        glUniform1i(uRefTexLoc, 0);

        glBegin(GL_TRIANGLE_STRIP);
        glVertex2f(-1f, -1f);
        glVertex2f(1f, -1f);
        glVertex2f(-1f, 1f);
        glVertex2f(1f, 1f);
        glEnd();

        glUseProgram(0);
        SwapBuffers(hDC);
    }

    // ===== Shader =====

    private void InitShader()
    {
        string vsSrc = @"
#version 130
void main() { gl_Position = gl_Vertex; }
";

        string fsSrc = @"
#version 130
uniform sampler2D uRefTex;   // референсная орбита, RGBA32F = (Zr.hi, Zr.lo, Zi.hi, Zi.lo)
uniform vec2  uScaleM;       // мантисса scale (df64 hi, lo), |hi| в [1,2)
uniform float uScaleE;       // экспонента scale: scale = mantissa * 2^uScaleE
uniform float uScaleApprox;  // приблизительный scale для косметики (0 на глубине)
uniform float uDepth;        // -log2(scale)
uniform int   uMaxIter;
uniform int   uRefLen;
uniform int   uTexW;
uniform vec2  uResolution;
uniform float uTime;
uniform float uTransition;

const int HARD_MAX_ITER = 4096;
const float PI2 = 6.28318530718;

// ===== df64: пара float (Dekker/Knuth) =====
vec2 dfSplit(float a){ const float S=4097.0; float t=S*a; float hi=t-(t-a); return vec2(hi, a-hi); }
vec2 twoSum(float a, float b){ float s=a+b; float v=s-a; return vec2(s,(a-(s-v))+(b-v)); }
vec2 quickTwoSum(float a, float b){ float s=a+b; return vec2(s, b-(s-a)); }
vec2 twoProd(float a, float b){
    float p=a*b; vec2 aa=dfSplit(a), bb=dfSplit(b);
    return vec2(p, ((aa.x*bb.x-p)+aa.x*bb.y+aa.y*bb.x)+aa.y*bb.y);
}
vec2 dfF(float a){ return vec2(a,0.0); }
vec2 df2(vec2 a){ return vec2(a.x*2.0, a.y*2.0); }   // умножение на 2 точное
vec2 dfAdd(vec2 a, vec2 b){
    vec2 s=twoSum(a.x,b.x); vec2 t=twoSum(a.y,b.y);
    s.y+=t.x; s=quickTwoSum(s.x,s.y); s.y+=t.y; s=quickTwoSum(s.x,s.y); return s;
}
vec2 dfSub(vec2 a, vec2 b){ return dfAdd(a, vec2(-b.x,-b.y)); }
vec2 dfMul(vec2 a, vec2 b){ vec2 p=twoProd(a.x,b.x); p.y+=a.x*b.y+a.y*b.x; return quickTwoSum(p.x,p.y); }

// ===== floatexp: значение = m * 2^e, m — df64-мантисса (|m.x| в [1,2)), e — целое в float =====
struct fe { vec2 m; float e; };
fe feNorm(vec2 m, float e){
    if (abs(m.x) < 1e-25) return fe(vec2(0.0), 0.0);   // ниже точности — считаем нулём
    float e2 = floor(log2(abs(m.x)));
    float s = exp2(-e2);                                // степень двойки -> умножение df64 точное
    return fe(vec2(m.x*s, m.y*s), e + e2);
}
fe feZero(){ return fe(vec2(0.0), 0.0); }
fe feFromDf(vec2 d){ return feNorm(d, 0.0); }
fe feFromF(float x){ return feNorm(vec2(x, 0.0), 0.0); }
fe feMul(fe a, fe b){ return feNorm(dfMul(a.m, b.m), a.e + b.e); }
fe feMulDf(fe a, vec2 z){ return feNorm(dfMul(a.m, z), a.e); }       // умножение на df64 ~O(1)
fe feScale2(fe a, float k){ return feNorm(vec2(a.m.x*k, a.m.y*k), a.e); } // k — степень двойки
fe feAdd(fe a, fe b){
    if (a.m.x == 0.0) return b;
    if (b.m.x == 0.0) return a;
    float de = a.e - b.e;
    if (de >= 0.0){
        float s = exp2(-de);                            // <=1, без переполнения
        return feNorm(dfAdd(a.m, vec2(b.m.x*s, b.m.y*s)), a.e);
    } else {
        float s = exp2(de);
        return feNorm(dfAdd(b.m, vec2(a.m.x*s, a.m.y*s)), b.e);
    }
}
fe feSub(fe a, fe b){ return feAdd(a, fe(vec2(-b.m.x, -b.m.y), b.e)); }
vec2 feToDf(fe a){                                       // схлопнуть в df64 (0 при сильном underflow)
    if (a.m.x == 0.0 || a.e < -120.0) return vec2(0.0);
    float s = exp2(a.e);
    return vec2(a.m.x*s, a.m.y*s);
}
bool feLtAbs(fe a, fe b){                                // |a| < |b| ?
    if (a.m.x == 0.0) return b.m.x != 0.0;
    if (b.m.x == 0.0) return false;
    if (a.e != b.e) return a.e < b.e;
    return abs(a.m.x) < abs(b.m.x);
}

// ===== шум для фона =====
float hash(vec2 p){ return fract(sin(dot(p, vec2(127.1,311.7)))*43758.5453123); }
float valueNoise(vec2 p){
    vec2 i=floor(p), f=fract(p); f=f*f*(3.0-2.0*f);
    float a=hash(i), b=hash(i+vec2(1.0,0.0)), c=hash(i+vec2(0.0,1.0)), d=hash(i+vec2(1.0,1.0));
    return mix(mix(a,b,f.x), mix(c,d,f.x), f.y);
}
float fbm(vec2 p){ float v=0.0,a=0.5; for(int i=0;i<4;++i){ v+=a*valueNoise(p); p=p*2.05+vec2(17.1,9.2); a*=0.5; } return v; }

vec3 palette(float t){
    vec3 a=vec3(0.50,0.45,0.55), b=vec3(0.50,0.48,0.45), c=vec3(1.0,1.0,1.0), d=vec3(0.0,0.15,0.55);
    return max(a+b*cos(PI2*(c*t+d)), vec3(0.0));
}
vec3 aces(vec3 x){ float a=2.51,b=0.03,c=2.43,d=0.59,e=0.14; return clamp((x*(a*x+b))/(x*(c*x+d)+e),0.0,1.0); }

vec4 fetchRef(int m){ return texelFetch(uRefTex, ivec2(m - (m/uTexW)*uTexW, m/uTexW), 0); }

void main()
{
    vec2 res = uResolution;
    vec2 frag = gl_FragCoord.xy;
    vec2 uv = frag/res;
    vec2 screen = uv*2.0 - 1.0;
    float aspect = res.x/res.y;
    float radius = length(screen);
    float lens = dot(screen, screen);
    float scA = uScaleApprox;

    vec2 warped = screen*(1.0 + 0.008*lens*sin(uTime*0.17));

    // dc = scale * offset, в floatexp (мантисса df64 + экспонента scale)
    fe dcx = feNorm(dfMul(uScaleM, dfF(warped.x*0.5)), uScaleE);
    fe dcy = feNorm(dfMul(uScaleM, dfF(warped.y*0.5/aspect)), uScaleE);

    fe dr = feZero(), di = feZero();   // дельта
    int m = 0;

    float logDeriv=0.0;                   // log|z'|: копим в лог-пространстве, чтобы float не переполнился
    float trapLine=1e9, trapCircle=1e9, trapCross=1e9, trapSpiral=1e9, trapPoint=1e9;

    int iter=0; bool escaped=false; float fr2=0.0;

    for (int i=0; i<HARD_MAX_ITER; ++i)
    {
        if (i >= uMaxIter) break;

        vec4 Zt = fetchRef(m);
        vec2 Zr = Zt.xy, Zi = Zt.zw;

        // z = Z + d   (d может быть исчезающе мала -> feToDf вернёт 0)
        vec2 zr = dfAdd(Zr, feToDf(dr));
        vec2 zi = dfAdd(Zi, feToDf(di));
        float zrf = zr.x, zif = zi.x;
        float z2 = zrf*zrf + zif*zif;

        // Ребейзинг (Zhuoran): |z| < |d| ?  Сравниваем в floatexp, чтобы не было underflow.
        fe dmag2 = feAdd(feMul(dr,dr), feMul(di,di));
        if (m >= uRefLen || feLtAbs(feFromF(z2), dmag2))
        {
            dr = feFromDf(zr); di = feFromDf(zi); m = 0;
            Zr = vec2(0.0); Zi = vec2(0.0);   // Z[0] == 0
        }

        fr2 = z2;

        float r = sqrt(z2 + 1e-12);
        logDeriv += log(2.0*r + 1e-20);   // |z'_{n+1}| ~= |2 z_n| * |z'_n|
        float ang = atan(zif, zrf);
        trapLine   = min(trapLine,   abs(zif - 0.13*sin(2.8*zrf + uTime*0.16)));
        trapCircle = min(trapCircle, abs(r - 0.58));
        trapCross  = min(trapCross,  min(abs(zrf), abs(zif)));
        trapSpiral = min(trapSpiral, abs(sin(6.0*ang + 4.0*r - uTime*0.22)));
        trapPoint  = min(trapPoint,  length(vec2(zrf+0.22, zif-0.18)));

        if (z2 > 4.0) { iter=i; escaped=true; break; }

        // d_{n+1} = 2*Z*d + d^2 + dc   (всё в floatexp)
        fe twoZdr = feScale2(feSub(feMulDf(dr, Zr), feMulDf(di, Zi)), 2.0); // 2*(Zr*dr - Zi*di)
        fe twoZdi = feScale2(feAdd(feMulDf(di, Zr), feMulDf(dr, Zi)), 2.0); // 2*(Zr*di + Zi*dr)
        fe drdr = feMul(dr, dr), didi = feMul(di, di), drdi = feMul(dr, di);
        fe ndr = feAdd(feAdd(twoZdr, feSub(drdr, didi)), dcx);
        fe ndi = feAdd(feAdd(twoZdi, feScale2(drdi, 2.0)), dcy);
        dr = ndr; di = ndi;

        m++;
        iter=i;
    }

    // ===== раскраска =====
    float nebula = fbm(screen*2.4 + vec2(uTime*0.02, -uTime*0.013));
    vec3 background = mix(vec3(0.006,0.009,0.020), vec3(0.020,0.034,0.052), uv.y);
    background += vec3(0.012,0.030,0.046)*nebula*(1.0 - smoothstep(0.15,1.4,radius));

    vec3 col;
    if (!escaped)
    {
        float vein  = pow(max(0.0, 1.0 - trapLine  *16.0), 6.0);
        float ring  = pow(max(0.0, 1.0 - trapCircle* 8.0), 5.0);
        float crs   = pow(max(0.0, 1.0 - trapCross * 9.0), 7.0);
        float pnt   = pow(max(0.0, 1.0 - trapPoint * 5.5), 8.0);
        float pulse = 0.7 + 0.3*sin(uTime*1.1 + trapCircle*16.0);
        col  = vec3(0.004,0.008,0.014);
        col += vec3(0.05,0.28,0.30)*vein*pulse;
        col += vec3(0.42,0.22,0.55)*ring*0.45;
        col += vec3(0.10,0.30,0.45)*crs*0.30;
        col += vec3(0.95,0.70,0.35)*pnt*0.30;
    }
    else
    {
        float log_zn = log(fr2)*0.5;
        float nu = log(log_zn/log(2.0))/log(2.0);
        float mu = float(iter) + 1.0 - nu;

        float depth = uDepth*0.6931472;
        float t = fract(mu*0.025 + depth*0.06 + uTime*0.015);
        float curved = pow(clamp(mu/float(uMaxIter),0.0,1.0), 0.5);

        vec3 baseCol = mix(palette(t), palette(t+0.5), 0.35*curved);
        float bands = 0.80 + 0.20*cos(mu*0.14 - uTime*0.4);

        float lnz = 0.5*log(fr2);                               // log|z|
        float log_de = -0.6931472 + lnz + log(max(lnz,1e-12)) - logDeriv; // log(0.5*|z|*ln|z|/|z'|)
        float log_pixel = -uDepth*0.6931472 - log(res.x);
        float g = exp(clamp(log_de - log_pixel, -50.0, 30.0));  // de/pixel — безразмерно, без переполнения
        float edge = 1.0 - smoothstep(0.0, 2.5, g);
        float halo = exp(-g/14.0);

        float orbit  = exp(-22.0*trapLine) + 0.55*exp(-18.0*trapCircle);
        float spiral = pow(max(0.0, 1.0 - trapSpiral), 9.0);

        col  = background*0.4;
        col += baseCol*bands*(0.7 + 0.3*sin(mu*0.5));
        col += vec3(0.10,0.45,0.55)*orbit*0.40;
        col += vec3(1.00,0.80,0.45)*halo*0.85;
        col += vec3(0.85,0.95,1.00)*edge*0.55;
        col += vec3(0.45,0.55,1.00)*spiral*0.20;
    }

    // звёзды и блики на отдалении
    vec2 sg=frag/8.0; vec2 scell=floor(sg); vec2 su=fract(sg)-0.5;
    float seed=hash(scell);
    float sm=step(0.988,seed);
    float ss=exp(-dot(su,su)*48.0);
    float sp=0.6+0.4*sin(uTime*(0.9+seed*1.7)+seed*17.0);
    float sv=smoothstep(0.6,2.9,scA);
    col += vec3(0.5,0.6,0.75)*sm*ss*sp*sv*0.35;

    float streak=exp(-abs(screen.y + 0.10*sin(screen.x*3.3+uTime*0.13))*30.0);
    col += vec3(0.05,0.12,0.18)*streak*0.18*smoothstep(0.8,3.0,scA);

    float vig=1.0 - smoothstep(0.4,1.7,lens);
    col *= 0.6 + 0.55*vig;
    col = aces(col*1.25);
    col = pow(col, vec3(0.95));
    col *= uTransition;
    col = clamp(col, 0.0, 1.0);

    gl_FragColor = vec4(col, 1.0);
}
";

        uint vs = glCreateShader(GL_VERTEX_SHADER);
        uint fs = glCreateShader(GL_FRAGMENT_SHADER);
        SetShaderSource(vs, vsSrc);
        SetShaderSource(fs, fsSrc);
        glCompileShader(vs);
        glCompileShader(fs);
        CheckShader(vs, "vertex");
        CheckShader(fs, "fragment");

        program = glCreateProgram();
        glAttachShader(program, vs);
        glAttachShader(program, fs);
        glLinkProgram(program);

        int status;
        glGetProgramiv(program, GL_LINK_STATUS, out status);
        if (status == 0) throw new Exception("Program link error: " + GetProgramLog(program));

        glDeleteShader(vs);
        glDeleteShader(fs);

        uScaleMLoc = glGetUniformLocation(program, "uScaleM");
        uScaleELoc = glGetUniformLocation(program, "uScaleE");
        uScaleApproxLoc = glGetUniformLocation(program, "uScaleApprox");
        uDepthLoc = glGetUniformLocation(program, "uDepth");
        uMaxIterLoc = glGetUniformLocation(program, "uMaxIter");
        uRefLenLoc = glGetUniformLocation(program, "uRefLen");
        uTexWLoc = glGetUniformLocation(program, "uTexW");
        uResolutionLoc = glGetUniformLocation(program, "uResolution");
        uTimeLoc = glGetUniformLocation(program, "uTime");
        uTransitionLoc = glGetUniformLocation(program, "uTransition");
        uRefTexLoc = glGetUniformLocation(program, "uRefTex");
    }

    private void SetShaderSource(uint shader, string src)
    {
        IntPtr[] ptrs = new IntPtr[1];
        int[] lengths = new int[1];
        lengths[0] = src.Length;
        ptrs[0] = Marshal.StringToHGlobalAnsi(src);
        glShaderSource(shader, 1, ptrs, lengths);
        Marshal.FreeHGlobal(ptrs[0]);
    }

    private void CheckShader(uint shader, string name)
    {
        int status;
        glGetShaderiv(shader, GL_COMPILE_STATUS, out status);
        if (status == 0) throw new Exception($"{name} shader compile error: {GetShaderLog(shader)}");
    }

    private string GetShaderLog(uint shader)
    {
        int len; glGetShaderiv(shader, GL_INFO_LOG_LENGTH, out len);
        if (len <= 1) return "";
        var sb = new StringBuilder(len);
        glGetShaderInfoLog(shader, len, out len, sb);
        return sb.ToString();
    }

    private string GetProgramLog(uint prog)
    {
        int len; glGetProgramiv(prog, GL_INFO_LOG_LENGTH, out len);
        if (len <= 1) return "";
        var sb = new StringBuilder(len);
        glGetProgramInfoLog(prog, len, out len, sb);
        return sb.ToString();
    }

    // ===== GL init =====

    private void InitGL()
    {
        hDC = GetDC(Handle);

        PIXELFORMATDESCRIPTOR pfd = new PIXELFORMATDESCRIPTOR();
        pfd.nSize = (ushort)Marshal.SizeOf(pfd);
        pfd.nVersion = 1;
        pfd.dwFlags = PFD_DRAW_TO_WINDOW | PFD_SUPPORT_OPENGL | PFD_DOUBLEBUFFER;
        pfd.iPixelType = PFD_TYPE_RGBA;
        pfd.cColorBits = 32;
        pfd.cAlphaBits = 8;
        pfd.cDepthBits = 0;

        int pf = ChoosePixelFormat(hDC, ref pfd);
        if (pf == 0) throw new Exception("ChoosePixelFormat failed.");
        if (!SetPixelFormat(hDC, pf, ref pfd)) throw new Exception("SetPixelFormat failed.");

        hRC = wglCreateContext(hDC);
        if (hRC == IntPtr.Zero) throw new Exception("wglCreateContext failed.");
        if (!wglMakeCurrent(hDC, hRC)) throw new Exception("wglMakeCurrent failed.");

        glClearColor(0f, 0f, 0f, 1f);
    }

    private void DestroyGL()
    {
        if (hRC != IntPtr.Zero)
        {
            wglMakeCurrent(IntPtr.Zero, IntPtr.Zero);
            wglDeleteContext(hRC);
            hRC = IntPtr.Zero;
        }
        if (hDC != IntPtr.Zero) { ReleaseDC(Handle, hDC); hDC = IntPtr.Zero; }
    }

    // ===== GL function loading =====

    private delegate uint d_glCreateShader(uint type);
    private delegate void d_glShaderSource(uint shader, int count, IntPtr[] strings, int[] lengths);
    private delegate void d_glCompileShader(uint shader);
    private delegate void d_glGetShaderiv(uint shader, uint pname, out int param);
    private delegate void d_glGetShaderInfoLog(uint shader, int maxLength, out int length, StringBuilder infoLog);
    private delegate uint d_glCreateProgram();
    private delegate void d_glAttachShader(uint program, uint shader);
    private delegate void d_glLinkProgram(uint program);
    private delegate void d_glGetProgramiv(uint program, uint pname, out int param);
    private delegate void d_glGetProgramInfoLog(uint program, int maxLength, out int length, StringBuilder infoLog);
    private delegate void d_glUseProgram(uint program);
    private delegate int d_glGetUniformLocation(uint program, string name);
    private delegate void d_glUniform1f(int loc, float v0);
    private delegate void d_glUniform1i(int loc, int v0);
    private delegate void d_glUniform2f(int loc, float v0, float v1);
    private delegate void d_glDeleteShader(uint shader);
    private delegate void d_glActiveTexture(uint texture);

    private static d_glCreateShader glCreateShader;
    private static d_glShaderSource glShaderSource;
    private static d_glCompileShader glCompileShader;
    private static d_glGetShaderiv glGetShaderiv;
    private static d_glGetShaderInfoLog glGetShaderInfoLog;
    private static d_glCreateProgram glCreateProgram;
    private static d_glAttachShader glAttachShader;
    private static d_glLinkProgram glLinkProgram;
    private static d_glGetProgramiv glGetProgramiv;
    private static d_glGetProgramInfoLog glGetProgramInfoLog;
    private static d_glUseProgram glUseProgram;
    private static d_glGetUniformLocation glGetUniformLocation;
    private static d_glUniform1f glUniform1f;
    private static d_glUniform1i glUniform1i;
    private static d_glUniform2f glUniform2f;
    private static d_glDeleteShader glDeleteShader;
    private static d_glActiveTexture glActiveTexture;

    private void LoadGLFunctions()
    {
        glCreateShader = Load<d_glCreateShader>("glCreateShader");
        glShaderSource = Load<d_glShaderSource>("glShaderSource");
        glCompileShader = Load<d_glCompileShader>("glCompileShader");
        glGetShaderiv = Load<d_glGetShaderiv>("glGetShaderiv");
        glGetShaderInfoLog = Load<d_glGetShaderInfoLog>("glGetShaderInfoLog");
        glCreateProgram = Load<d_glCreateProgram>("glCreateProgram");
        glAttachShader = Load<d_glAttachShader>("glAttachShader");
        glLinkProgram = Load<d_glLinkProgram>("glLinkProgram");
        glGetProgramiv = Load<d_glGetProgramiv>("glGetProgramiv");
        glGetProgramInfoLog = Load<d_glGetProgramInfoLog>("glGetProgramInfoLog");
        glUseProgram = Load<d_glUseProgram>("glUseProgram");
        glGetUniformLocation = Load<d_glGetUniformLocation>("glGetUniformLocation");
        glUniform1f = Load<d_glUniform1f>("glUniform1f");
        glUniform1i = Load<d_glUniform1i>("glUniform1i");
        glUniform2f = Load<d_glUniform2f>("glUniform2f");
        glDeleteShader = Load<d_glDeleteShader>("glDeleteShader");
        glActiveTexture = Load<d_glActiveTexture>("glActiveTexture");
    }

    private T Load<T>(string name) where T : class
    {
        IntPtr addr = wglGetProcAddress(name);
        if (addr == IntPtr.Zero) throw new Exception("Cannot load GL function: " + name);
        return Marshal.GetDelegateForFunctionPointer(addr, typeof(T)) as T;
    }

    // ===== Win32 + базовый OpenGL =====

    private const int WM_ERASEBKGND = 0x0014;

    private const int PFD_DRAW_TO_WINDOW = 0x0004;
    private const int PFD_SUPPORT_OPENGL = 0x0020;
    private const int PFD_DOUBLEBUFFER = 0x0001;
    private const byte PFD_TYPE_RGBA = 0;

    private const uint GL_COLOR_BUFFER_BIT = 0x4000;
    private const uint GL_TRIANGLE_STRIP = 0x0005;

    private const uint GL_VERTEX_SHADER = 0x8B31;
    private const uint GL_FRAGMENT_SHADER = 0x8B30;
    private const uint GL_COMPILE_STATUS = 0x8B81;
    private const uint GL_LINK_STATUS = 0x8B82;
    private const uint GL_INFO_LOG_LENGTH = 0x8B84;

    private const uint GL_TEXTURE_2D = 0x0DE1;
    private const int GL_RGBA32F = 0x8814;
    private const uint GL_RGBA = 0x1908;
    private const uint GL_FLOAT = 0x1406;
    private const uint GL_NEAREST = 0x2600;
    private const uint GL_TEXTURE_MIN_FILTER = 0x2801;
    private const uint GL_TEXTURE_MAG_FILTER = 0x2800;
    private const uint GL_TEXTURE_WRAP_S = 0x2802;
    private const uint GL_TEXTURE_WRAP_T = 0x2803;
    private const uint GL_CLAMP_TO_EDGE = 0x812F;
    private const uint GL_TEXTURE0 = 0x84C0;

    [StructLayout(LayoutKind.Sequential)]
    private struct PIXELFORMATDESCRIPTOR
    {
        public ushort nSize, nVersion;
        public uint dwFlags;
        public byte iPixelType, cColorBits, cRedBits, cRedShift,
        cGreenBits, cGreenShift, cBlueBits, cBlueShift,
        cAlphaBits, cAlphaShift, cAccumBits, cAccumRedBits,
        cAccumGreenBits, cAccumBlueBits, cAccumAlphaBits,
        cDepthBits, cStencilBits, cAuxBuffers, iLayerType,
        bReserved;
        public uint dwLayerMask, dwVisibleMask, dwDamageMask;
    }

    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern int ChoosePixelFormat(IntPtr dc, ref PIXELFORMATDESCRIPTOR p);
    [DllImport("gdi32.dll")] static extern bool SetPixelFormat(IntPtr dc, int pf, ref PIXELFORMATDESCRIPTOR p);
    [DllImport("gdi32.dll")] static extern bool SwapBuffers(IntPtr dc);

    [DllImport("opengl32.dll")] static extern IntPtr wglCreateContext(IntPtr dc);
    [DllImport("opengl32.dll")] static extern bool wglMakeCurrent(IntPtr dc, IntPtr rc);
    [DllImport("opengl32.dll")] static extern bool wglDeleteContext(IntPtr rc);
    [DllImport("opengl32.dll")] static extern IntPtr wglGetProcAddress(string name);

    [DllImport("opengl32.dll")] static extern void glClearColor(float r, float g, float b, float a);
    [DllImport("opengl32.dll")] static extern void glClear(uint mask);
    [DllImport("opengl32.dll")] static extern void glViewport(int x, int y, int w, int h);
    [DllImport("opengl32.dll")] static extern void glBegin(uint mode);
    [DllImport("opengl32.dll")] static extern void glEnd();
    [DllImport("opengl32.dll")] static extern void glVertex2f(float x, float y);

    [DllImport("opengl32.dll")] static extern void glGenTextures(int n, uint[] textures);
    [DllImport("opengl32.dll")] static extern void glBindTexture(uint target, uint texture);
    [DllImport("opengl32.dll")] static extern void glTexParameteri(uint target, uint pname, int param);
    [DllImport("opengl32.dll")] static extern void glTexImage2D(uint target, int level, int internalformat, int width, int height, int border, uint format, uint type, IntPtr pixels);
    [DllImport("opengl32.dll")] static extern void glTexSubImage2D(uint target, int level, int xoffset, int yoffset, int width, int height, uint format, uint type, IntPtr pixels);
}
