// ============================================================
// STCMarketFilter.cs — Validación de condiciones de mercado
// Proyecto: SmoothTrendAI  |  Prefijo: STC
//
// Lógica compartida por el indicador SmoothTrendCloud (flechas) y la
// estrategia STCFollower (entradas). Bloquea señales cuando:
//
//   1. RANGO        — Choppiness Index alto (precio sin desplazamiento neto)
//                     o la nube cambió de color demasiadas veces (whipsaw).
//   2. VOLATILIDAD  — Expansión brusca: ATR corto / ATR largo (barras de
//                     tiempo) o velocidad de formación de barras corta / larga
//                     (barras Range/Renko, cuyo ATR es casi constante).
//   3. EXTENSIÓN    — Precio demasiado alejado de la nube en la dirección de
//                     la señal (medido en múltiplos de ATR largo).
//
// Es una clase plana (sin dependencias de NinjaScript): el host llama
// Update(...) UNA vez por barra cerrada de la serie primaria, también en
// histórico, para que los buffers estén calientes al pasar a tiempo real.
// ============================================================
using System;
using System.Collections.Generic;

namespace NinjaTrader.NinjaScript.Indicators
{
    public class STCMarketFilter
    {
        // ─── Configuración: rango ─────────────────────────────────────────
        public bool   UseChop          = true;
        public int    ChopPeriod       = 14;
        public double ChopMax          = 61.8;   // > umbral = rango

        public bool   UseFlips         = true;
        public int    FlipLookback     = 30;
        public int    MaxFlips         = 3;      // > MaxFlips cambios de color = whipsaw

        // ─── Configuración: volatilidad extrema ───────────────────────────
        public bool   UseVolSpike      = true;
        public int    VolShortBars     = 5;
        public int    VolLongBars      = 50;
        public double VolSpikeMax      = 3.0;    // ratio corto/largo > umbral = spike

        // ─── Configuración: extensión respecto a la nube ──────────────────
        public bool   UseExtension     = true;
        public double MaxExtensionATR  = 1.5;    // distancia al borde de la nube / ATR largo

        // Tope por barra para la duración (s): evita que el hueco entre
        // sesiones infle la duración media larga y dispare falsos spikes.
        private const double MaxBarSeconds = 900;

        // ─── Buffers (más reciente al final) ──────────────────────────────
        private readonly List<double> _tr     = new List<double>();
        private readonly List<double> _high   = new List<double>();
        private readonly List<double> _low    = new List<double>();
        private readonly List<double> _secs   = new List<double>();
        private readonly List<bool>   _flip   = new List<bool>();
        private double   _prevClose = double.NaN;
        private DateTime _prevTime  = DateTime.MinValue;
        private bool?    _prevUp;

        // ─── Resultados de la última barra ────────────────────────────────
        public double Chop       { get; private set; } = double.NaN;
        public int    Flips      { get; private set; }
        public double AtrRatio   { get; private set; } = double.NaN;
        public double SpeedRatio { get; private set; } = double.NaN;
        public double VolRatio   { get; private set; } = double.NaN;
        public double AtrLong    { get; private set; } = double.NaN;
        public double CloudTop   { get; private set; }
        public double CloudBottom{ get; private set; }
        public double LastClose  { get; private set; }

        public bool IsChoppy   => UseChop  && !double.IsNaN(Chop) && Chop > ChopMax;
        public bool IsWhipsaw  => UseFlips && Flips > MaxFlips;
        public bool IsRange    => IsChoppy || IsWhipsaw;
        public bool IsVolatile => UseVolSpike && !double.IsNaN(VolRatio) && VolRatio > VolSpikeMax;

        private int Capacity => Math.Max(Math.Max(ChopPeriod, FlipLookback), VolLongBars) + 2;

        /// <summary>Alimentar con la barra recién cerrada de la serie primaria.</summary>
        public void Update(DateTime time, double high, double low, double close,
                           double triggerVal, double smoothVal)
        {
            double tr = double.IsNaN(_prevClose)
                ? high - low
                : Math.Max(high, _prevClose) - Math.Min(low, _prevClose);

            double secs = _prevTime == DateTime.MinValue
                ? double.NaN
                : Math.Min(MaxBarSeconds, Math.Max(1.0, (time - _prevTime).TotalSeconds));

            bool up   = triggerVal > smoothVal;
            bool flip = _prevUp.HasValue && _prevUp.Value != up;

            Push(_tr, tr); Push(_high, high); Push(_low, low); Push(_flip, flip);
            if (!double.IsNaN(secs)) Push(_secs, secs);

            _prevClose = close;
            _prevTime  = time;
            _prevUp    = up;

            CloudTop    = Math.Max(triggerVal, smoothVal);
            CloudBottom = Math.Min(triggerVal, smoothVal);
            LastClose   = close;

            Recalcular();
        }

        private void Push<T>(List<T> buf, T v)
        {
            buf.Add(v);
            int cap = Capacity;
            if (buf.Count > cap) buf.RemoveRange(0, buf.Count - cap);
        }

        private static double MeanLast(List<double> buf, int n)
        {
            if (n <= 0 || buf.Count < n) return double.NaN;
            double s = 0;
            for (int i = buf.Count - n; i < buf.Count; i++) s += buf[i];
            return s / n;
        }

        private void Recalcular()
        {
            // ── Choppiness Index ─────────────────────────────────────────
            int n = ChopPeriod;
            if (n >= 2 && _tr.Count >= n)
            {
                double sumTr = 0, hh = double.MinValue, ll = double.MaxValue;
                for (int i = _tr.Count - n; i < _tr.Count; i++)
                {
                    sumTr += _tr[i];
                    hh = Math.Max(hh, _high[i]);
                    ll = Math.Min(ll, _low[i]);
                }
                double rango = hh - ll;
                Chop = rango > 0 && sumTr > 0
                    ? 100.0 * Math.Log10(sumTr / rango) / Math.Log10(n)
                    : 100.0;
            }
            else Chop = double.NaN;

            // ── Cambios de color de la nube ──────────────────────────────
            int flips = 0;
            for (int i = Math.Max(0, _flip.Count - FlipLookback); i < _flip.Count; i++)
                if (_flip[i]) flips++;
            Flips = flips;

            // ── Volatilidad: ATR corto/largo y velocidad corta/larga ─────
            double atrS = MeanLast(_tr, VolShortBars);
            double atrL = MeanLast(_tr, VolLongBars);
            AtrLong  = atrL;
            AtrRatio = atrL > 0 ? atrS / atrL : double.NaN;

            double secS = MeanLast(_secs, VolShortBars);
            double secL = MeanLast(_secs, VolLongBars);
            SpeedRatio = secS > 0 && !double.IsNaN(secL) ? secL / secS : double.NaN;

            VolRatio = double.IsNaN(AtrRatio) ? SpeedRatio
                     : double.IsNaN(SpeedRatio) ? AtrRatio
                     : Math.Max(AtrRatio, SpeedRatio);
        }

        /// <summary>
        /// Distancia del cierre al borde de la nube en la dirección de la señal,
        /// en múltiplos de ATR largo. ≤0 = dentro de la nube o del lado contrario.
        /// </summary>
        public double ExtensionATR(bool isLong)
        {
            if (!(AtrLong > 0)) return 0;
            double dist = isLong ? LastClose - CloudTop : CloudBottom - LastClose;
            return dist / AtrLong;
        }

        public bool IsExtended(bool isLong) =>
            UseExtension && ExtensionATR(isLong) > MaxExtensionATR;

        /// <summary>
        /// true = condiciones OK para operar. Si es false, <paramref name="razon"/>
        /// contiene el motivo corto (RANGO / VOLATIL / EXTENDIDO) con el detalle.
        /// </summary>
        public bool Permite(bool isLong, out string razon)
        {
            if (IsChoppy)
            {
                razon = $"RANGO  CHOP={Chop:F1} >{ChopMax:F1}";
                return false;
            }
            if (IsWhipsaw)
            {
                razon = $"RANGO  {Flips} cambios de nube en {FlipLookback} barras (máx {MaxFlips})";
                return false;
            }
            if (IsVolatile)
            {
                razon = $"VOLATIL  ratio={VolRatio:F2} >{VolSpikeMax:F2}  (ATR×{AtrRatio:F2} vel×{SpeedRatio:F2})";
                return false;
            }
            if (IsExtended(isLong))
            {
                razon = $"EXTENDIDO  {ExtensionATR(isLong):F2} ATR de la nube >{MaxExtensionATR:F2}";
                return false;
            }
            razon = null;
            return true;
        }

        /// <summary>Línea corta para dashboards.</summary>
        public string Resumen()
        {
            string reg = IsRange ? "▬ RANGO" : IsVolatile ? "⚡ VOLÁTIL" : "✓ OK";
            return $"{reg}  CHOP={Fmt(Chop)} flips={Flips} vol×{Fmt(VolRatio)}";
        }

        private static string Fmt(double v) => double.IsNaN(v) ? "—" : v.ToString("F1");
    }
}
