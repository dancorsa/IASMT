// ============================================================
// STCBigFlowLink.cs — Enlace opcional con GammaContext GCIBigFlow (v1.5+)
// Proyecto: SmoothTrendAI  |  Prefijo: STC
//
// GCIBigFlow detecta operaciones grandes (burbujas) y deja niveles de
// soporte/resistencia donde ocurrieron. Se calcula localmente con ticks,
// así que en histórico necesita Tick Replay.
//
// Se crea y se lee por REFLEXIÓN a propósito: si STCFollower llamara a la
// factory GCIBigFlow(...) directamente, en un equipo sin GammaContext no
// compilaría NADA de NinjaScript (NT8 compila todo en un solo ensamblado).
// Así, sin GammaContext, el enlace queda en Ok=false y la estrategia sigue.
// ============================================================
#region Using declarations
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.Indicators;
#endregion

namespace NinjaTrader.NinjaScript.Strategies
{
    public sealed class STCBigFlowLink
    {
        public bool   Ok    { get; private set; }
        public string Error { get; private set; }

        private Indicator      _ind;
        private Series<double> _sup, _res, _bubPrice, _bubDir, _bubVol, _bubBar, _bigBuy, _bigSell;

        /// <summary>Licencia guardada por el GEX Panel de GammaContext (null si no hay).</summary>
        public static string LicenciaDelGexPanel()
        {
            try
            {
                string path = Path.Combine(NinjaTrader.Core.Globals.UserDataDir, "GammaContext_GexPanel_Settings.txt");
                if (!File.Exists(path)) return null;
                foreach (string line in File.ReadAllLines(path))
                    if (line.StartsWith("LicenseKey=", StringComparison.OrdinalIgnoreCase))
                    {
                        string v = line.Substring("LicenseKey=".Length).Trim();
                        return v.Length > 0 ? v : null;
                    }
            }
            catch { }
            return null;
        }

        /// <summary>Crea GCIBigFlow como indicador hospedado. Llamar en State.DataLoaded.</summary>
        public bool Crear(NinjaScriptBase host, string licenseKey, bool consistentBidAsk,
                          int minVolume, int aggWindowMs, int extremeBars, int extremeTolTicks)
        {
            Ok = false;
            try
            {
                if (string.IsNullOrWhiteSpace(licenseKey)) licenseKey = LicenciaDelGexPanel();
                if (string.IsNullOrWhiteSpace(licenseKey)) { Error = "sin licencia (ni en la estrategia ni en el GEX Panel)"; return false; }

                MethodInfo factory = host.GetType()
                    .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .FirstOrDefault(m =>
                    {
                        if (m.Name != "GCIBigFlow") return false;
                        var p = m.GetParameters();
                        return p.Length == 6 && p[0].ParameterType == typeof(string) && p[1].ParameterType.IsEnum;
                    });
                if (factory == null) { Error = "GammaContext v1.5+ no instalado (falta GCIBigFlow)"; return false; }

                Type   modeType = factory.GetParameters()[1].ParameterType;
                string modeName = consistentBidAsk ? "ConsistentBidAsk" : "BigTrades";
                if (!Enum.IsDefined(modeType, modeName)) { Error = "modo " + modeName + " no existe en esta versión"; return false; }
                object mode = Enum.Parse(modeType, modeName);

                _ind = factory.Invoke(host, new object[] { licenseKey, mode, minVolume, aggWindowMs, extremeBars, extremeTolTicks }) as Indicator;
                if (_ind == null) { Error = "la factory GCIBigFlow no devolvió un indicador"; return false; }

                _sup      = Serie("SupportLevel");
                _res      = Serie("ResistanceLevel");
                _bubPrice = Serie("LastBubblePrice");
                _bubDir   = Serie("LastBubbleDir");
                _bubVol   = Serie("LastBubbleVolume");
                _bubBar   = Serie("LastBubbleBar");
                _bigBuy   = Serie("BigBuyVolume");
                _bigSell  = Serie("BigSellVolume");
                if (_sup == null || _res == null) { Error = "GCIBigFlow sin series SupportLevel/ResistanceLevel (¿cambió la versión?)"; return false; }

                Ok = true;
                return true;
            }
            catch (Exception ex)
            {
                Error = (ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex).Message;
                return false;
            }
        }

        private Series<double> Serie(string name)
        {
            PropertyInfo p = _ind.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            return p != null ? p.GetValue(_ind) as Series<double> : null;
        }

        /// <summary>Fuerza el cálculo del indicador hasta la barra actual del host.</summary>
        public void Sincronizar()
        {
            if (!Ok) return;
            try { _ind.Update(); } catch { }
        }

        // Series del vendor: 0 / NaN / sin dato = no hay nivel (con licencia inválida pone todo a 0).
        private static double Val(Series<double> s)
        {
            if (s == null) return double.NaN;
            try
            {
                if (!s.IsValidDataPoint(0)) return double.NaN;
                double v = s[0];
                return double.IsNaN(v) || double.IsInfinity(v) || v == 0 ? double.NaN : v;
            }
            catch { return double.NaN; }
        }

        public double Soporte       { get { return Val(_sup); } }
        public double Resistencia   { get { return Val(_res); } }
        public double BurbujaPrecio { get { return Val(_bubPrice); } }
        public double BurbujaDir    { get { return Val(_bubDir); } }
        public double BurbujaVol    { get { return Val(_bubVol); } }
        public double BurbujaBarra  { get { return Val(_bubBar); } }
        public double CompraGrande  { get { return Val(_bigBuy); } }
        public double VentaGrande   { get { return Val(_bigSell); } }

        /// <summary>
        /// Nivel BigFlow en la dirección del trade: resistencia por encima (LONG)
        /// o soporte por debajo (SHORT). NaN si no hay nivel en ese lado.
        /// </summary>
        public double NivelEnContra(bool isLong, double precio)
        {
            double lvl = isLong ? Resistencia : Soporte;
            if (double.IsNaN(lvl)) return double.NaN;
            return (isLong ? lvl > precio : lvl < precio) ? lvl : double.NaN;
        }

        public static string F(double v)
        {
            return double.IsNaN(v) ? "" : v.ToString("0.####", CultureInfo.InvariantCulture);
        }
    }
}
