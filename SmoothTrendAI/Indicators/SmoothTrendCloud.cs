#region Using declarations
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Media;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.Data;
using NinjaTrader.NinjaScript;
using NinjaTrader.Gui.Tools;
using NinjaTrader.NinjaScript.DrawingTools;
using Newtonsoft.Json.Linq;
using System.Xml.Serialization;
#endregion

namespace NinjaTrader.NinjaScript.Indicators
{
    // Converter que muestra "Claude" / "OpenAI" como dropdown en el panel de propiedades de NT8
    public class STCIAProviderConverter : System.ComponentModel.TypeConverter
    {
        public override bool GetStandardValuesSupported(
            System.ComponentModel.ITypeDescriptorContext ctx) => true;
        public override bool GetStandardValuesExclusive(
            System.ComponentModel.ITypeDescriptorContext ctx) => true;
        public override StandardValuesCollection GetStandardValues(
            System.ComponentModel.ITypeDescriptorContext ctx)
            => new StandardValuesCollection(new[] { "Claude", "OpenAI" });
    }

    /// <summary>
    /// SmoothTrendCloud — Indicador de nube de doble EMA independiente.
    /// TriggerLine    = EMA(Input, TriggerPeriod)
    /// SmoothTrendLine = EMA(TriggerLine, SmoothPeriod)  ← EMA de EMA
    ///
    /// El fondo de cada barra se pinta con el color de la nube activa
    /// (opacidad configurable). Para ver la nube llena entre las dos líneas,
    /// agregar el indicador en un panel separado (IsOverlay = false desde
    /// el panel de propiedades del chart). En el panel de precios, el color
    /// de fondo es el efecto visual disponible.
    ///
    /// Detecta señales:
    ///   Tipo 1 — Cruce (HasCrossUpSignal / HasCrossDownSignal)
    ///   Tipo 2 — Toque de nube sin cruce (TouchedCloudFromAbove / TouchedCloudFromBelow)
    /// </summary>
    public class SmoothTrendCloud : Indicator
    {
        // ─── Serie interna para EMA-de-EMA ────────────────────────────────
        private Series<double> _triggerSeries;
        private EMA            _emaOfTrigger;

        // ─── Estado de la nube ─────────────────────────────────────────────
        private int  _barsInCurrentColor;
        private bool _lastColorWasUp;

        // ─── Señales públicas ──────────────────────────────────────────────
        private bool _hasCrossUpSignal;
        private bool _hasCrossDownSignal;
        private bool _touchedCloudFromAbove;
        private bool _touchedCloudFromBelow;

        // ─── Brushes con alfa pre-calculados ──────────────────────────────
        private SolidColorBrush _upBrush;
        private SolidColorBrush _downBrush;

        // ─── Rastreo de segmentos de color para Draw.Region ───────────────
        private int        _segmentStartBar;
        private Queue<int> _oldSegmentBars;
        private const int  SEGMENT_LOOKBACK = 300;

        // ─── Historial de señales visibles (flechas + texto IA + niveles) ─
        // Cada señal se registra como un paquete de tags; solo se conservan
        // las MAX_VISIBLE_SIGNALS más recientes — al llegar una nueva, el
        // paquete más viejo se borra completo, sin importar cuántas barras
        // hayan pasado (reemplaza el criterio anterior basado en barras).
        private readonly Queue<List<string>> _signalHistory = new Queue<List<string>>();
        private const int MAX_VISIBLE_SIGNALS = 2;

        // ─── Validación IA ─────────────────────────────────────────────────
        private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        private bool   _isRealtime;
        private string _lastAIDecision = "—";
        private string _lastSignalTime = "—";
        // Cola thread-safe: las acciones de dibujo del callback async se encolan
        // aquí y se ejecutan en el próximo OnBarUpdate (contexto NT8 correcto).
        private readonly ConcurrentQueue<Action> _pendingDraws = new ConcurrentQueue<Action>();

        // ─── Confluencia M15 ───────────────────────────────────────────────
        private bool _m15CloudIsUp;
        private int  _idxM15 = -1;

        // ─── Log de señales rechazadas ─────────────────────────────────────
        private string _rejectedLogPath;
        private static readonly object _logLock = new object();
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // ─── VWAP intradiario ─────────────────────────────────────────────
        private double   _vwapNumer;
        private double   _vwapDenom;
        private DateTime _vwapDate    = DateTime.MinValue;
        private double   _currentVWAP;

        // ─── Contador de señales por sesión ───────────────────────────────
        private int      _senalesHoy;
        private DateTime _fechaContador = DateTime.MinValue;

        // ─── Filtro de régimen (rango vs tendencia) ───────────────────────
        private ADX  _adxTrend;
        private bool _isTrending;

        // ─── Filtro de condiciones de mercado (rango / volatilidad / extensión)
        private STCMarketFilter _mktFilter;

        // ─── BigFlow (GammaContext v1.5, opcional): niveles de operaciones grandes
        private NinjaTrader.NinjaScript.Strategies.STCBigFlowLink _bf;
        private string _bfResumen = "";

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Description  = "Nube de doble EMA — SmoothTrendCloud. Señales Tipo 1 (cruce) y Tipo 2 (toque sin cruce).";
                Name         = "SmoothTrendCloud";
                Calculate    = Calculate.OnBarClose;
                IsOverlay    = true;
                DisplayInDataBox = true;
                ScaleJustification = NinjaTrader.Gui.Chart.ScaleJustification.Right;
                IsSuspendedWhileInactive = false;

                TriggerPeriod           = 12;
                SmoothPeriod            = 12;
                RegionOpacity           = 10;
                UpTrendColor            = Brushes.Cyan;
                DownTrendColor          = Brushes.Orange;
                ShowSignalArrows        = true;
                MinTrendBarsForPullback = 8;
                ShowType2Arrows         = true;
                EnableAIValidation      = false;
                AIProvider              = "Claude";
                AIApiKey                = "";
                AIMinConfidence         = 0.60;
                EnableAlerts            = true;
                ShowDashboard           = true;
                UseM15Confluence        = false;
                ShowEntryLevels         = true;
                LevelStopBufferTicks    = 3;
                LevelTP1Ratio           = 2.0;
                LevelTP2Ratio           = 4.0;
                UseTimeFilter           = false;
                LogRejectedSignals      = true;
                ShowVWAP                = true;
                TickValue               = 2.0;
                VWAPSessionResetHour    = 18;
                ShowTrendRegime         = true;
                ADXPeriod               = 14;
                ADXMinTrend             = 15;
                UseMarketFilter         = true;
                MktMaxExtensionATR      = 0.75;
                UseBigFlowFilter        = true;
                BigFlowRoomRisk         = 1.0;
                BigFlowConsistentBidAsk = false;
                BigFlowMinVolume        = 50;
                BigFlowAggWindowMs      = 300;
                BigFlowExtremeBars      = 20;
                BigFlowExtremeTolTicks  = 4;
                BigFlowLicenseKey       = "";

                // Plot 0: TriggerLine (EMA rápida)
                AddPlot(new Stroke(Brushes.DodgerBlue, 2), PlotStyle.Line, "TriggerLine");
                // Plot 1: SmoothTrendLine (EMA de EMA)
                AddPlot(new Stroke(Brushes.Gold, 2),       PlotStyle.Line, "SmoothTrendLine");
                // Plot 2: VWAP intradiario
                AddPlot(new Stroke(Brushes.Yellow, DashStyleHelper.Dash, 1), PlotStyle.Line, "VWAP");
            }
            else if (State == State.Configure)
            {
                _triggerSeries = new Series<double>(this);
                if (UseM15Confluence)
                {
                    AddDataSeries(BarsPeriodType.Minute, 15);
                    _idxM15 = 1;
                }
            }
            else if (State == State.DataLoaded)
            {
                _emaOfTrigger       = EMA(_triggerSeries, SmoothPeriod);
                _adxTrend           = ADX(ADXPeriod);
                _mktFilter          = new STCMarketFilter
                {
                    // Validación 2026-12-10: rango y volatilidad no mejoraron resultados
                    // en MNQ → solo se filtra por precio alejado de la nube.
                    UseChop         = false,
                    UseFlips        = false,
                    UseVolSpike     = false,
                    MaxExtensionATR = MktMaxExtensionATR
                };
                // BigFlow solo cuando el indicador dibuja flechas en un chart.
                // Hospedado en una estrategia (STCFollower) no se crea: la estrategia
                // ya carga su propio GCIBigFlow y aquí sería una segunda instancia.
                _bf = null;
                _bfResumen = "";
                if (UseBigFlowFilter && (ShowSignalArrows || ShowType2Arrows)
                    && !(Parent is NinjaTrader.NinjaScript.Strategies.Strategy))
                {
                    _bf = new NinjaTrader.NinjaScript.Strategies.STCBigFlowLink();
                    if (_bf.Crear(this, BigFlowLicenseKey, BigFlowConsistentBidAsk,
                                  BigFlowMinVolume, BigFlowAggWindowMs, BigFlowExtremeBars, BigFlowExtremeTolTicks))
                    {
                        _bfResumen = "activo";
                        if (Bars != null && !Bars.IsTickReplay)
                            Print("[STC] BigFlow: Tick Replay desactivado — en barras históricas no habrá datos " +
                                  "(las flechas pasadas no se filtran por BigFlow).");
                    }
                    else
                    {
                        _bfResumen = "no disponible: " + _bf.Error;
                        Print($"[STC] BigFlow no disponible: {_bf.Error} — el indicador sigue sin este filtro.");
                        _bf = null;
                    }
                }

                _barsInCurrentColor = 0;
                _lastColorWasUp     = true;
                _segmentStartBar    = 0;
                _oldSegmentBars     = new Queue<int>();
                _signalHistory.Clear();
                _isRealtime         = false;
                _vwapNumer          = 0;
                _vwapDenom          = 0;
                _vwapDate           = DateTime.MinValue;
                _currentVWAP        = 0;
                _senalesHoy         = 0;
                _fechaContador      = DateTime.MinValue;
                RebuildBrushes();

                if (LogRejectedSignals)
                {
                    _rejectedLogPath = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                        "NinjaTrader 8",
                        $"STC_rechazadas_{DateTime.Today:yyyyMMdd}.csv");
                    if (!System.IO.File.Exists(_rejectedLogPath))
                        System.IO.File.WriteAllText(_rejectedLogPath,
                            "Timestamp,Instrumento,Direccion,Tipo,Razon," +
                            "BarrasEnColor,NubeTicks,RSI,Sesion,Detalle\n");
                }
            }
            else if (State == State.Realtime)
            {
                _isRealtime = true;
            }
        }

        protected override void OnBarUpdate()
        {
            // ── Manejo de la serie M15 (confluencia multi-timeframe) ──────────
            if (BarsInProgress == _idxM15)
            {
                if (CurrentBars[_idxM15] >= 20)
                    _m15CloudIsUp = Closes[_idxM15][0] > EMA(BarsArray[_idxM15], 20)[0];
                return;
            }

            // Ignorar cualquier serie secundaria adicional (ej. Daily o M15 que
            // la estrategia embebedora haya registrado con AddDataSeries).
            // Sin este guard, esas barras resetean las señales del cloud y
            // corrompen HasCrossUpSignal / TouchedCloudFromAbove, etc.
            if (BarsInProgress != 0) return;

            // Ejecutar acciones de dibujo pendientes del callback async de IA.
            // Cada lambda coloca objetos en barras históricas (bAgo > 0), por eso
            // es necesario ForceRefresh() para que NT8 repinte esas posiciones.
            bool _hadPending = false;
            Action pendingDraw;
            while (_pendingDraws.TryDequeue(out pendingDraw))
            {
                try   { pendingDraw?.Invoke(); }
                catch (Exception ex)
                {
                    NinjaTrader.Code.Output.Process(
                        $"[STC] Error draw pendiente: {ex.Message}",
                        NinjaTrader.NinjaScript.PrintTo.OutputTab1);
                }
                _hadPending = true;
            }
            if (_hadPending) ForceRefresh();

            if (CurrentBar < Math.Max(TriggerPeriod, SmoothPeriod) + 1)
                return;

            // ── Régimen de mercado (rango vs tendencia, vía ADX) ──────────
            _isTrending = CurrentBar >= ADXPeriod && _adxTrend[0] >= ADXMinTrend;

            // ── Reset contador diario ─────────────────────────────────────
            if (Time[0].Date != _fechaContador)
            {
                _senalesHoy    = 0;
                _fechaContador = Time[0].Date;
            }

            // ── VWAP intradiario — reset en inicio de sesión Globex ──────
            // La sesión Globex de CME arranca a las VWAPSessionResetHour (18:00 ET).
            // Barras antes de esa hora pertenecen a la sesión del día anterior.
            DateTime sesionFecha = Time[0].TimeOfDay.TotalHours >= VWAPSessionResetHour
                ? Time[0].Date
                : Time[0].Date.AddDays(-1);
            if (sesionFecha != _vwapDate)
            {
                _vwapNumer = 0;
                _vwapDenom = 0;
                _vwapDate  = sesionFecha;
            }
            double tp = (High[0] + Low[0] + Close[0]) / 3.0;
            _vwapNumer  += tp * Volume[0];
            _vwapDenom  += Volume[0];
            _currentVWAP = _vwapDenom > 0 ? _vwapNumer / _vwapDenom : Close[0];
            if (ShowVWAP)
                Values[2][0] = _currentVWAP;
            else
                PlotBrushes[2][0] = Brushes.Transparent;

            // ── Calcular TriggerLine (primer EMA) ─────────────────────────
            double triggerVal = EMA(Input, TriggerPeriod)[0];
            _triggerSeries[0] = triggerVal;

            // ── Calcular SmoothTrendLine (EMA del primer EMA) ─────────────
            double smoothVal = _emaOfTrigger[0];

            // ── Asignar plots ─────────────────────────────────────────────
            TriggerLine[0]     = triggerVal;
            SmoothTrendLine[0] = smoothVal;

            // ── Condiciones de mercado (rango / volatilidad / extensión) ──
            _mktFilter.Update(Time[0], High[0], Low[0], Close[0], triggerVal, smoothVal);

            // ── Color de la nube y conteo de barras consecutivas ──────────
            bool cloudIsUp = triggerVal > smoothVal;

            if (cloudIsUp != _lastColorWasUp)
            {
                // Cerrar el segmento anterior con Draw.Region permanente
                int prevLen = CurrentBar - _segmentStartBar;
                if (prevLen > 0)
                {
                    string prevTag = $"CS_{_segmentStartBar}";
                    Draw.Region(this, prevTag, prevLen, 1,
                                TriggerLine, SmoothTrendLine,
                                null, _lastColorWasUp ? UpTrendColor : DownTrendColor,
                                RegionOpacity);
                    _oldSegmentBars.Enqueue(_segmentStartBar);

                    // Eliminar segmentos más antiguos que SEGMENT_LOOKBACK barras
                    while (_oldSegmentBars.Count > 0 &&
                           CurrentBar - _oldSegmentBars.Peek() > SEGMENT_LOOKBACK)
                        RemoveDrawObject($"CS_{_oldSegmentBars.Dequeue()}");
                }
                _segmentStartBar    = CurrentBar;
                _barsInCurrentColor = 1;
                _lastColorWasUp     = cloudIsUp;
                RebuildBrushes();
            }
            else
            {
                _barsInCurrentColor++;
            }

            // ── Colorear el plot según la dirección ───────────────────────
            PlotBrushes[0][0] = cloudIsUp ? Brushes.DodgerBlue : Brushes.OrangeRed;
            PlotBrushes[1][0] = cloudIsUp ? Brushes.Cyan       : Brushes.Orange;

            // ── Fondo de barra (tinte de nube en el panel del chart) ──────
            BackBrushes[0] = cloudIsUp ? _upBrush : _downBrush;

            // ── Nube rellena entre las dos líneas (segmento actual) ───────
            int curLen = CurrentBar - _segmentStartBar;
            if (curLen >= 0)
                Draw.Region(this, "CS_Current", curLen, 0,
                            TriggerLine, SmoothTrendLine,
                            null, cloudIsUp ? UpTrendColor : DownTrendColor,
                            RegionOpacity);

            // ── Detección de cruces (Tipo 1) ──────────────────────────────
            _hasCrossUpSignal   = CrossAbove(TriggerLine, SmoothTrendLine, 1);
            _hasCrossDownSignal = CrossBelow(TriggerLine, SmoothTrendLine, 1);

            if (ShowSignalArrows)
            {
                bool horarioOkT1 = !UseTimeFilter || EsHorarioCalidad();
                if (_hasCrossUpSignal)
                {
                    if (!horarioOkT1)
                        LogRechazada("LONG", "TrendStart", "Horario",
                                     $"hora={Time[0]:HH:mm}");
                    else if (!MercadoBloquea("LONG", "TrendStart"))
                    {
                        if (_isRealtime) _senalesHoy++;
                        string crUpTag = "CrUp_" + CurrentBar;
                        Draw.ArrowUp(this, crUpTag, true, 0,
                            Low[0] - TickSize * 4, Brushes.Lime);
                        var crUpTags = new List<string> { crUpTag };
                        if (ShowEntryLevels && _isRealtime)
                        {
                            double entryP = Close[0];
                            double atrP   = CurrentBar >= 20 ? ATR(14)[0] : TickSize * 10;
                            double stopD  = Math.Max(CloudWidth * 1.5,
                                                Math.Max(atrP * 1.3, 6 * TickSize));
                            crUpTags.AddRange(DibujarNiveles(true, CurrentBar, entryP,
                                           entryP - stopD,
                                           entryP + stopD * LevelTP1Ratio,
                                           entryP + stopD * LevelTP2Ratio));
                        }
                        RegisterSignal(crUpTags);
                        if (EnableAlerts && _isRealtime)
                            Alert("STC_CrUp_" + CurrentBar, Priority.High,
                                  $"SmoothTrendCloud — Cruce LONG {Instrument.FullName}",
                                  NinjaTrader.Core.Globals.InstallDir + @"\sounds\Alert2.wav",
                                  30, Brushes.LimeGreen, Brushes.Black);
                    }
                }
                if (_hasCrossDownSignal)
                {
                    if (!horarioOkT1)
                        LogRechazada("SHORT", "TrendStart", "Horario",
                                     $"hora={Time[0]:HH:mm}");
                    else if (!MercadoBloquea("SHORT", "TrendStart"))
                    {
                        if (_isRealtime) _senalesHoy++;
                        string crDnTag = "CrDn_" + CurrentBar;
                        Draw.ArrowDown(this, crDnTag, true, 0,
                            High[0] + TickSize * 4, Brushes.Red);
                        var crDnTags = new List<string> { crDnTag };
                        if (ShowEntryLevels && _isRealtime)
                        {
                            double entryP = Close[0];
                            double atrP   = CurrentBar >= 20 ? ATR(14)[0] : TickSize * 10;
                            double stopD  = Math.Max(CloudWidth * 1.5,
                                                Math.Max(atrP * 1.3, 6 * TickSize));
                            crDnTags.AddRange(DibujarNiveles(false, CurrentBar, entryP,
                                           entryP + stopD,
                                           entryP - stopD * LevelTP1Ratio,
                                           entryP - stopD * LevelTP2Ratio));
                        }
                        RegisterSignal(crDnTags);
                        if (EnableAlerts && _isRealtime)
                            Alert("STC_CrDn_" + CurrentBar, Priority.High,
                                  $"SmoothTrendCloud — Cruce SHORT {Instrument.FullName}",
                                  NinjaTrader.Core.Globals.InstallDir + @"\sounds\Alert3.wav",
                                  30, Brushes.OrangeRed, Brushes.Black);
                    }
                }
            }

            // ── Detección de toque de nube sin cruce (Tipo 2) ─────────────
            // Solo válido cuando la nube lleva al menos MinTrendBarsForPullback barras
            // en el mismo color (tendencia establecida, no ruido inicial).
            _touchedCloudFromAbove = false;
            _touchedCloudFromBelow = false;

            if (_barsInCurrentColor >= MinTrendBarsForPullback)
            {
                double cloudTop    = Math.Max(triggerVal, smoothVal);
                double cloudBottom = Math.Min(triggerVal, smoothVal);

                if (cloudIsUp)
                {
                    // Tendencia alcista: mecha baja toca la nube pero cierra
                    // por encima del límite inferior → rechazo sin cruce
                    _touchedCloudFromAbove =
                        Low[0]   <= cloudTop    &&
                        Close[0] > cloudBottom;
                }
                else
                {
                    // Tendencia bajista: mecha alta toca la nube pero cierra
                    // por debajo del límite superior
                    _touchedCloudFromBelow =
                        High[0]  >= cloudBottom &&
                        Close[0] < cloudTop;
                }
            }

            // ── Señales visuales Tipo 2 (CloudPullback para trading manual) ──
            if (ShowType2Arrows)
            {
                bool horarioOk = !UseTimeFilter || EsHorarioCalidad();
                if (_touchedCloudFromAbove)
                {
                    if (!horarioOk)
                        LogRechazada("LONG", "CloudPullback", "Horario",
                                     $"hora={Time[0]:HH:mm}");
                    else if (!MercadoBloquea("LONG", "CloudPullback"))
                    {
                        bool m15Ok = _idxM15 < 0 || !UseM15Confluence || _m15CloudIsUp;
                        if (m15Ok)
                            EmitirSenalManual("LONG", CurrentBar, Low[0] - TickSize * 6);
                        else
                            LogRechazada("LONG", "CloudPullback", "M15",
                                         $"m15=bajista señal=LONG barras={_barsInCurrentColor}");
                    }
                }
                if (_touchedCloudFromBelow)
                {
                    if (!horarioOk)
                        LogRechazada("SHORT", "CloudPullback", "Horario",
                                     $"hora={Time[0]:HH:mm}");
                    else if (!MercadoBloquea("SHORT", "CloudPullback"))
                    {
                        bool m15Ok = _idxM15 < 0 || !UseM15Confluence || !_m15CloudIsUp;
                        if (m15Ok)
                            EmitirSenalManual("SHORT", CurrentBar, High[0] + TickSize * 6);
                        else
                            LogRechazada("SHORT", "CloudPullback", "M15",
                                         $"m15=alcista señal=SHORT barras={_barsInCurrentColor}");
                    }
                }
            }

            // ── Dashboard de estado ──────────────────────────────────────────
            if (ShowDashboard) ActualizarDashboard();
        }

        // ─── Filtro de mercado: true = señal bloqueada (y registrada) ──────
        private bool MercadoBloquea(string direction, string setupType)
        {
            string razon;
            if (UseMarketFilter && _mktFilter != null && !_mktFilter.Permite(direction == "LONG", out razon))
            {
                LogRechazada(direction, setupType, razon.Split(' ')[0], razon);
                return true;
            }
            return BigFlowBloquea(direction, setupType);
        }

        // ─── BigFlow: ¿hay un nivel de operaciones grandes antes del objetivo? ─
        // Espacio medido en múltiplos del riesgo (distancia al stop), igual que
        // STCFollower con TP1Ratio=1.0: 1.0 = el nivel debe estar a ≥ 1R.
        private bool BigFlowBloquea(string direction, string setupType)
        {
            if (_bf == null || !_bf.Ok) return false;
            _bf.Sincronizar();

            bool   isLong = direction == "LONG";
            double stopD  = DistanciaStop(isLong, setupType);
            double lvl    = _bf.NivelEnContra(isLong, Close[0]);
            if (double.IsNaN(lvl) || stopD <= 0)
            {
                _bfResumen = "sin nivel en contra";
                return false;
            }
            double room  = Math.Abs(lvl - Close[0]);
            double ratio = room / stopD;
            _bfResumen = $"{(isLong ? "R" : "S")}={lvl:F2} espacio={room:F2} ({ratio:F2}R)";
            if (ratio >= BigFlowRoomRisk) return false;

            LogRechazada(direction, setupType, "BIGFLOW",
                         $"nivel={lvl:F2} espacio={room:F2} ({ratio:F2}R < {BigFlowRoomRisk:F2}R)");
            return true;
        }

        // Mismo stop que dibujan los niveles de entrada (TrendStart / CloudPullback)
        private double DistanciaStop(bool isLong, string setupType)
        {
            double atrP = CurrentBar >= 20 ? ATR(14)[0] : TickSize * 10;
            if (setupType == "TrendStart")
                return Math.Max(CloudWidth * 1.5, Math.Max(atrP * 1.3, 6 * TickSize));
            double distV = isLong
                ? Close[0] - (Low[0]  - LevelStopBufferTicks * TickSize)
                : (High[0] + LevelStopBufferTicks * TickSize) - Close[0];
            return Math.Max(distV, Math.Max(atrP * 1.3, 6 * TickSize));
        }

        // ─── Señal manual Tipo 2 con validación IA opcional ───────────────
        private void EmitirSenalManual(string direction, int barNum, double price)
        {
            if (_isRealtime) _senalesHoy++;
            bool isLong = direction == "LONG";
            string arrowTag = isLong ? $"T2_Up_{barNum}" : $"T2_Dn_{barNum}";
            string textTag  = $"T2_Txt_{barNum}";

            if (!EnableAIValidation || string.IsNullOrEmpty(AIApiKey) || !_isRealtime)
            {
                // Sin IA o barra histórica: flecha directa
                if (isLong)
                    Draw.ArrowUp(this,   arrowTag, false, 0, price, Brushes.Lime);
                else
                    Draw.ArrowDown(this, arrowTag, false, 0, price, Brushes.Magenta);

                var manualTags = new List<string> { arrowTag };
                if (ShowEntryLevels && _isRealtime)
                {
                    double entryP = Close[0];
                    double atrP   = CurrentBar >= 20 ? ATR(14)[0] : TickSize * 10;
                    double distV  = isLong
                        ? entryP - (Low[0]  - LevelStopBufferTicks * TickSize)
                        : (High[0] + LevelStopBufferTicks * TickSize) - entryP;
                    double stopD  = Math.Max(distV, Math.Max(atrP * 1.3, 6 * TickSize));
                    manualTags.AddRange(DibujarNiveles(isLong, barNum, entryP,
                                   isLong ? entryP - stopD : entryP + stopD,
                                   isLong ? entryP + stopD * LevelTP1Ratio : entryP - stopD * LevelTP1Ratio,
                                   isLong ? entryP + stopD * LevelTP2Ratio : entryP - stopD * LevelTP2Ratio));
                }
                RegisterSignal(manualTags);

                if (EnableAlerts && _isRealtime)
                {
                    _lastSignalTime = Time[0].ToString("HH:mm");
                    Alert($"STC_T2_{direction}_{barNum}", Priority.High,
                          $"SmoothTrendCloud — CloudPullback {direction} {Instrument.FullName}",
                          NinjaTrader.Core.Globals.InstallDir + @"\sounds\Alert1.wav",
                          30, isLong ? Brushes.LimeGreen : Brushes.DeepPink, Brushes.Black);
                }
                return;
            }

            _lastSignalTime  = Time[0].ToString("HH:mm");
            _lastAIDecision  = "consultando...";

            // Con IA en tiempo real: marcador de espera mientras llega respuesta
            string waitTag = $"T2_Wait_{barNum}";
            Draw.Dot(this, waitTag, false, 0, price, Brushes.Gray);

            // Capturar datos de la barra actual (Task.Run corre en hilo aparte)
            double rsi     = CurrentBar >= 20 ? RSI(Input, 14, 3)[0] : 50.0;
            double atrTks  = CurrentBar >= 20 && TickSize > 0 ? ATR(14)[0] / TickSize : 10.0;
            double smaVol  = SMA(Volume, 20)[0];
            double volRat  = smaVol > 0 ? Volume[0] / smaVol : 1.0;
            double cwTicks = TickSize > 0 ? CloudWidth / TickSize : 0;
            string instr   = Instrument?.FullName ?? "Unknown";
            double closeP  = Close[0];
            double highP   = High[0];
            double lowP    = Low[0];
            double trigP   = TriggerLine[0];
            double smthP   = SmoothTrendLine[0];
            int    barsCol = _barsInCurrentColor;
            double minConf = AIMinConfidence;
            string prov    = AIProvider;
            string apiKey  = AIApiKey;
            TimeSpan hora  = Time[0].TimeOfDay;
            // Datos para niveles de entrada (capturar antes del Task.Run)
            bool   showLvls  = ShowEntryLevels;
            double atrPrice  = CurrentBar >= 20 ? ATR(14)[0] : TickSize * 10;
            int    stopBuff  = LevelStopBufferTicks;
            double tp1Ratio  = LevelTP1Ratio;
            double tp2Ratio  = LevelTP2Ratio;
            double tickSz    = TickSize;
            // Datos para log de rechazadas por IA
            bool   logRej    = LogRejectedSignals;
            string logPath   = _rejectedLogPath;
            string tsLog     = Time[0].ToString("yyyy-MM-dd HH:mm:ss");
            double h_log     = Time[0].TimeOfDay.TotalHours;
            string sesLog    = h_log >= 9.5  && h_log <= 11.5 ? "apertura"
                             : h_log >= 14.0 && h_log <= 15.5 ? "tarde-NY"
                             : h_log >= 11.5 && h_log <= 14.0 ? "mediodia"
                             : "fuera-horario";

            Task.Run(async () =>
            {
                bool approved = false;
                double conf   = 0;
                string reason = "";
                try
                {
                    (approved, conf, reason) = await ValidarConIAAsync(
                        direction, instr, closeP, highP, lowP,
                        trigP, smthP, cwTicks, barsCol,
                        rsi, atrTks, volRat, minConf, prov, apiKey, hora);
                }
                catch (Exception ex)
                {
                    reason = "error";
                    NinjaTrader.Code.Output.Process(
                        $"[SmoothTrendCloud IA] {ex.Message}",
                        NinjaTrader.NinjaScript.PrintTo.OutputTab1);
                }

                // Encolar el dibujo para el próximo OnBarUpdate (contexto NT8 correcto).
                // barsAgo se calcula en el momento de ejecución para ubicar el objeto
                // en la barra de señal aunque hayan cerrado barras durante la espera.
                bool   approvedCap  = approved;
                double confCap      = conf;
                string reasonCap    = reason;
                _pendingDraws.Enqueue(() =>
                {
                    int bAgo = Math.Max(0, CurrentBar - barNum);
                    RemoveDrawObject(waitTag);
                    if (approvedCap)
                    {
                        _lastAIDecision = $"✓ {direction} {confCap * 100:F0}%";
                        if (isLong)
                            Draw.ArrowUp(this,   arrowTag, false, bAgo, price, Brushes.SpringGreen);
                        else
                            Draw.ArrowDown(this, arrowTag, false, bAgo, price, Brushes.DeepPink);

                        Draw.Text(this, textTag,
                            $"IA {confCap * 100:F0}%\n{reasonCap}",
                            bAgo, price + (isLong ? -tickSz * 12 : tickSz * 12),
                            isLong ? Brushes.SpringGreen : Brushes.DeepPink);

                        var aiTags = new List<string> { arrowTag, textTag };
                        if (showLvls)
                        {
                            double distV = isLong
                                ? closeP - (lowP  - stopBuff * tickSz)
                                : (highP + stopBuff * tickSz) - closeP;
                            double stopD = Math.Max(distV, Math.Max(atrPrice * 1.3, 6 * tickSz));
                            aiTags.AddRange(DibujarNiveles(isLong, barNum, closeP,
                                           isLong ? closeP - stopD : closeP + stopD,
                                           isLong ? closeP + stopD * tp1Ratio : closeP - stopD * tp1Ratio,
                                           isLong ? closeP + stopD * tp2Ratio : closeP - stopD * tp2Ratio,
                                           bAgo));
                        }
                        RegisterSignal(aiTags);

                        if (EnableAlerts)
                            Alert($"STC_AI_{direction}_{barNum}", Priority.High,
                                  $"IA aprueba — CloudPullback {direction} {confCap*100:F0}%",
                                  NinjaTrader.Core.Globals.InstallDir + @"\sounds\Alert1.wav",
                                  30, isLong ? Brushes.LimeGreen : Brushes.DeepPink, Brushes.Black);
                    }
                    else
                    {
                        _lastAIDecision = $"✗ {reasonCap}";
                        Draw.Text(this, textTag,
                            $"✗ {reasonCap}",
                            bAgo, price + (isLong ? -tickSz * 12 : tickSz * 12),
                            Brushes.DimGray);
                        RegisterSignal(new List<string> { textTag });

                        if (logRej && !string.IsNullOrEmpty(logPath))
                        {
                            string line =
                                $"{tsLog},{instr},{direction},CloudPullback,IA," +
                                $"{barsCol},{cwTicks:F1},{rsi:F1},{sesLog}," +
                                $"\"conf={confCap:P0} {reasonCap.Replace("\"", "'")}\"\n";
                            lock (_logLock)
                                try { System.IO.File.AppendAllText(logPath, line); } catch { }
                        }
                    }
                });
            });
        }

        private static async Task<(bool Approved, double Confidence, string Reason)>
            ValidarConIAAsync(
                string direction, string instrument,
                double close, double high, double low,
                double triggerLine, double smoothLine,
                double cloudWidthTicks, int barsInColor,
                double rsi, double atrTicks, double volumeRatio,
                double minConfidence, string provider, string apiKey,
                TimeSpan timeOfDay)
        {
            // Clasificar sesión para dar contexto al AI
            double h = timeOfDay.TotalHours;
            string sesion = h >= 9.5  && h <= 11.5 ? "apertura-NY (alta volatilidad)"
                          : h >= 14.0 && h <= 15.5 ? "tarde-NY (momentum claro)"
                          : h >= 11.5 && h <= 14.0 ? "mediodia-bajo-volumen"
                          : "fuera-horario-principal";

            // Fuerza relativa de la vela de rechazo: rango vs cuerpo
            double rango  = high - low;
            double cuerpo = Math.Abs(close - (high + low + close) / 3.0) * 3;
            string calidadVela = rango > 0 && (cuerpo / rango) < 0.4
                ? "rechazo-fuerte" : "rechazo-debil";

            const string SYSTEM =
                "Eres un analista técnico experto en futuros US (NQ, ES, MNQ). " +
                "Recibes señales CloudPullback donde el CÓDIGO ya verificó: " +
                "precio tocó el borde de la nube EMA y cerró dentro de la tendencia, " +
                "con mínimo de barras en color requeridas. " +
                "TU JUICIO añade valor en: calidad real de la vela de rechazo, " +
                "contexto de sesión (evitar señales en baja liquidez), " +
                "RSI en zona neutra (35-65), volumen >= 0.8x promedio. " +
                "Rechaza solo si hay razón técnica clara. No repitas lo que el código ya filtró. " +
                "Responde ÚNICAMENTE con JSON exacto: " +
                "{\"approved\":true/false,\"confidence\":0.0-1.0,\"reason\":\"máx 6 palabras\"}";

            string payload = $"{{" +
                $"\"instrument\":\"{JEsc(instrument)}\"," +
                $"\"direction\":\"{direction}\"," +
                $"\"sesion\":\"{sesion}\"," +
                $"\"calidad_vela\":\"{calidadVela}\"," +
                $"\"cloud_width_ticks\":{cloudWidthTicks:F1}," +
                $"\"bars_in_color\":{barsInColor}," +
                $"\"rsi_14\":{rsi:F1}," +
                $"\"atr_ticks\":{atrTicks:F1}," +
                $"\"volume_ratio\":{volumeRatio:F2}," +
                $"\"close\":{close:F2}," +
                $"\"high\":{high:F2}," +
                $"\"low\":{low:F2}" +
                $"}}";

            string responseText;

            if (provider == "Claude")
            {
                string body = $"{{\"model\":\"claude-haiku-4-5-20251001\",\"max_tokens\":80," +
                              $"\"system\":\"{JEsc(SYSTEM)}\"," +
                              $"\"messages\":[{{\"role\":\"user\",\"content\":\"{JEsc(payload)}\"}}]}}";

                var req = new HttpRequestMessage(HttpMethod.Post,
                    "https://api.anthropic.com/v1/messages");
                req.Headers.Add("x-api-key", apiKey);
                req.Headers.Add("anthropic-version", "2023-06-01");
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");

                var resp = await _http.SendAsync(req).ConfigureAwait(false);
                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                responseText = JObject.Parse(json)["content"]?[0]?["text"]?.ToString() ?? "";
            }
            else // OpenAI
            {
                string body = $"{{\"model\":\"gpt-4o-mini\",\"max_tokens\":80," +
                              $"\"messages\":[" +
                              $"{{\"role\":\"system\",\"content\":\"{JEsc(SYSTEM)}\"}}," +
                              $"{{\"role\":\"user\",\"content\":\"{JEsc(payload)}\"}}]}}";

                var req = new HttpRequestMessage(HttpMethod.Post,
                    "https://api.openai.com/v1/chat/completions");
                req.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", apiKey);
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");

                var resp = await _http.SendAsync(req).ConfigureAwait(false);
                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                responseText = JObject.Parse(json)["choices"]?[0]?["message"]?["content"]?.ToString() ?? "";
            }

            // Extraer JSON de la respuesta
            int s = responseText.IndexOf('{');
            int e = responseText.LastIndexOf('}');
            if (s >= 0 && e > s)
                responseText = responseText.Substring(s, e - s + 1);

            var parsed  = JObject.Parse(responseText);
            bool ok     = parsed["approved"]?.Value<bool>() ?? false;
            double c    = parsed["confidence"]?.Value<double>() ?? 0;
            string rsn  = parsed["reason"]?.Value<string>() ?? "";
            return (ok && c >= minConfidence, c, rsn);
        }

        private static string JEsc(string s) =>
            s.Replace("\\", "\\\\").Replace("\"", "\\\"")
             .Replace("\n", "\\n").Replace("\r", "");

        // ─── Dashboard de estado en el chart ──────────────────────────────
        private void ActualizarDashboard()
        {
            string dir    = _lastColorWasUp ? "▲ Alcista" : "▼ Bajista";
            string m15    = _idxM15 < 0    ? "—"
                          : _m15CloudIsUp   ? "▲" : "▼";
            string conflu = _idxM15 >= 0 && UseM15Confluence
                          ? $" | M15: {m15}" : "";

            string filtros =
                $"TF:{(UseTimeFilter       ? "✓" : "—")}  " +
                $"M15:{(UseM15Confluence   ? "✓" : "—")}  " +
                $"LOG:{(LogRejectedSignals ? "✓" : "—")}";

            string vwapLinea = _currentVWAP > 0
                ? $"VWAP : {_currentVWAP:F2}  {(Close[0] > _currentVWAP ? "▲ arriba" : "▼ abajo")}"
                : "VWAP : calculando...";

            string regimenLinea = ShowTrendRegime
                ? $"Régimen: {(_isTrending ? "▲ Tendencia" : "▬ Rango")}  (ADX={AdxValue:F1})\n"
                : "";

            string text =
                $"── SmoothTrendCloud ──\n" +
                $"Nube : {dir} ({_barsInCurrentColor} barras){conflu}\n" +
                $"Señal: {_lastSignalTime}  (hoy: {_senalesHoy})\n" +
                $"{vwapLinea}\n" +
                regimenLinea +
                (UseMarketFilter && _mktFilter != null ? $"Mercado: {_mktFilter.Resumen()}\n" : "") +
                (UseBigFlowFilter && _bfResumen.Length > 0 ? $"BigFlow: {_bfResumen}\n" : "") +
                $"IA   : {_lastAIDecision}\n" +
                $"Filtros: {filtros}";

            Draw.TextFixed(this, "STC_Dashboard", text,
                           TextPosition.TopRight,
                           Brushes.WhiteSmoke,
                           new SimpleFont("Courier New", 10) { Bold = true },
                           Brushes.Transparent,
                           new SolidColorBrush(Color.FromArgb(170, 15, 15, 25)),
                           90);
        }

        // ─── Niveles de entrada/stop/TP en el chart ───────────────────────
        // barsAgoOffset: cuántas barras han pasado desde la barra de señal.
        // Cuando se llama desde OnBarUpdate síncronamente = 0.
        // Cuando se llama desde la cola de pendientes = CurrentBar - barNum.
        // Devuelve los tags dibujados para que el llamador los incluya en
        // el paquete de RegisterSignal (ver más arriba).
        private List<string> DibujarNiveles(bool isLong, int barNum,
                                     double entry, double stopP, double tp1P, double tp2P,
                                     int barsAgoOffset = 0)
        {
            if (TickSize <= 0) return new List<string>();
            const int lineW = 5; // ancho en barras de las líneas horizontales
            double stopT = Math.Abs(entry - stopP) / TickSize;
            double r1T   = Math.Abs(tp1P  - entry) / TickSize;
            double r2T   = Math.Abs(tp2P  - entry) / TickSize;

            int endB   = barsAgoOffset;
            int startB = endB + lineW;
            int textB  = endB + 1;

            string tagNLE = $"NLE_{barNum}",  tagNLS  = $"NLS_{barNum}";
            string tagNLT1 = $"NLT1_{barNum}", tagNLT2 = $"NLT2_{barNum}";
            string tagNTE = $"NTE_{barNum}",  tagNTS  = $"NTS_{barNum}";
            string tagNTT1 = $"NTT1_{barNum}", tagNTT2 = $"NTT2_{barNum}";

            // Líneas horizontales (5 barras de ancho desde la barra de señal)
            Draw.Line(this, tagNLE,  startB, entry, endB, entry, Brushes.WhiteSmoke);
            Draw.Line(this, tagNLS,  startB, stopP, endB, stopP, Brushes.OrangeRed);
            Draw.Line(this, tagNLT1, startB, tp1P,  endB, tp1P,  Brushes.LimeGreen);
            Draw.Line(this, tagNLT2, startB, tp2P,  endB, tp2P,  Brushes.SpringGreen);

            // Etiquetas de precio en cada nivel
            Draw.Text(this, tagNTE,  $"ENTRADA  {entry:F2}", textB, entry, Brushes.WhiteSmoke);
            double riskDollars = stopT * TickValue;
            Draw.Text(this, tagNTS,
                      $"STOP  {stopP:F2}  (-{stopT:F0}t / ${riskDollars:F0})",
                      textB, stopP, Brushes.OrangeRed);
            Draw.Text(this, tagNTT1, $"TP1  {tp1P:F2}  (+{r1T:F0}t / 1R)",
                      textB, tp1P,  Brushes.LimeGreen);
            Draw.Text(this, tagNTT2, $"TP2  {tp2P:F2}  (+{r2T:F0}t / 2R)",
                      textB, tp2P,  Brushes.SpringGreen);

            return new List<string> { tagNLE, tagNLS, tagNLT1, tagNLT2, tagNTE, tagNTS, tagNTT1, tagNTT2 };
        }

        // ─── Ventanas de horario de calidad (hora local del chart) ────────
        // Ventana 1: 10:00–11:30  |  Ventana 2: 14:00–15:30
        private bool EsHorarioCalidad()
        {
            double h = Time[0].TimeOfDay.TotalHours;
            return (h >= 10.0 && h <= 11.5) || (h >= 14.0 && h <= 15.5);
        }

        // ─── Log de señales rechazadas (solo en tiempo real) ──────────────
        private void LogRechazada(string direction, string setupType,
                                   string reason, string detail = "")
        {
            if (!LogRejectedSignals || !_isRealtime || string.IsNullOrEmpty(_rejectedLogPath))
                return;
            try
            {
                double rsi = CurrentBar >= 20 ? RSI(Input, 14, 3)[0] : 0;
                double cwT = TickSize > 0 ? CloudWidth / TickSize : 0;
                double h   = Time[0].TimeOfDay.TotalHours;
                string ses = h >= 9.5  && h <= 11.5 ? "apertura"
                           : h >= 14.0 && h <= 15.5 ? "tarde-NY"
                           : h >= 11.5 && h <= 14.0 ? "mediodia" : "fuera-horario";
                string line =
                    $"{Time[0]:yyyy-MM-dd HH:mm:ss}," +
                    $"{Instrument?.FullName ?? "—"}," +
                    $"{direction},{setupType},{reason}," +
                    $"{_barsInCurrentColor},{cwT.ToString("F1", Inv)},{rsi.ToString("F1", Inv)},{ses}," +
                    $"\"{detail.Replace("\"", "'")}\"\n";
                lock (_logLock)
                    System.IO.File.AppendAllText(_rejectedLogPath, line);
            }
            catch { }
        }

        // ─── Registrar una señal y podar las más viejas ────────────────────
        // Recibe todos los tags dibujados para una señal (flecha, texto IA,
        // niveles de entrada) como un solo paquete; al superar
        // MAX_VISIBLE_SIGNALS, el paquete más viejo se borra completo.
        private void RegisterSignal(List<string> tags)
        {
            _signalHistory.Enqueue(tags);
            while (_signalHistory.Count > MAX_VISIBLE_SIGNALS)
                foreach (var tag in _signalHistory.Dequeue())
                    RemoveDrawObject(tag);
        }

        // ─── Reconstruir brushes con la opacidad actual ────────────────────
        private void RebuildBrushes()
        {
            byte a = (byte)Math.Max(5, Math.Min(255, RegionOpacity * 255 / 100));

            Color cu = ((SolidColorBrush)UpTrendColor).Color;
            _upBrush = new SolidColorBrush(Color.FromArgb(a, cu.R, cu.G, cu.B));
            _upBrush.Freeze();

            Color cd = ((SolidColorBrush)DownTrendColor).Color;
            _downBrush = new SolidColorBrush(Color.FromArgb(a, cd.R, cd.G, cd.B));
            _downBrush.Freeze();
        }

        // ─── Plots públicos ────────────────────────────────────────────────
        [Browsable(false)]
        [XmlIgnore]
        public Series<double> TriggerLine     => Values[0];

        [Browsable(false)]
        [XmlIgnore]
        public Series<double> SmoothTrendLine => Values[1];

        // ─── Propiedades de señal ──────────────────────────────────────────
        public bool   HasCrossUpSignal      => _hasCrossUpSignal;
        public bool   HasCrossDownSignal    => _hasCrossDownSignal;
        public bool   TouchedCloudFromAbove => _touchedCloudFromAbove;
        public bool   TouchedCloudFromBelow => _touchedCloudFromBelow;
        public double TriggerValue          => Values[0].IsValidDataPoint(0) ? Values[0][0] : 0;
        public double SmoothValue           => Values[1].IsValidDataPoint(0) ? Values[1][0] : 0;
        public double CloudWidth            => Math.Abs(TriggerValue - SmoothValue);
        public string CurrentCloudColor     => _lastColorWasUp ? "Up" : "Down";
        public int    BarsInCurrentColor    => _barsInCurrentColor;
        public bool   IsTrending            => _isTrending;
        public double AdxValue              => _adxTrend != null && _adxTrend.IsValidDataPoint(0) ? _adxTrend[0] : 0;

        // ─── Parámetros editables ──────────────────────────────────────────
        [NinjaScriptProperty]
        [Range(1, 200)]
        [Display(Name = "Período TriggerLine (EMA rápida)",
                 Description = "Período de la EMA rápida sobre el precio",
                 Order = 1, GroupName = "Parámetros")]
        public int TriggerPeriod { get; set; }

        [NinjaScriptProperty]
        [Range(1, 200)]
        [Display(Name = "Período SmoothTrendLine (EMA de EMA)",
                 Description = "Período del segundo EMA aplicado sobre TriggerLine",
                 Order = 2, GroupName = "Parámetros")]
        public int SmoothPeriod { get; set; }

        [NinjaScriptProperty]
        [Range(1, 50)]
        [Display(Name = "Barras mínimas en tendencia (pullback)",
                 Description = "La nube debe llevar al menos N barras en el mismo color antes de considerar un toque como retroceso Tipo 2",
                 Order = 3, GroupName = "Parámetros")]
        public int MinTrendBarsForPullback { get; set; }

        [NinjaScriptProperty]
        [Range(1, 100)]
        [Display(Name = "Opacidad del fondo (%)",
                 Description = "Intensidad del color de fondo de la nube (1=casi transparente, 100=sólido)",
                 Order = 4, GroupName = "Visualización")]
        public int RegionOpacity { get; set; }

        [NinjaScriptProperty]
        [XmlIgnore]
        [Display(Name = "Color tendencia alcista",
                 Order = 5, GroupName = "Visualización")]
        public Brush UpTrendColor { get; set; }

        [Browsable(false)]
        public string UpTrendColorSerializable
        {
            get => Serialize.BrushToString(UpTrendColor);
            set => UpTrendColor = Serialize.StringToBrush(value);
        }

        [NinjaScriptProperty]
        [XmlIgnore]
        [Display(Name = "Color tendencia bajista",
                 Order = 6, GroupName = "Visualización")]
        public Brush DownTrendColor { get; set; }

        [Browsable(false)]
        public string DownTrendColorSerializable
        {
            get => Serialize.BrushToString(DownTrendColor);
            set => DownTrendColor = Serialize.StringToBrush(value);
        }

        [NinjaScriptProperty]
        [Display(Name = "Mostrar flechas en cruces",
                 Order = 7, GroupName = "Visualización")]
        public bool ShowSignalArrows { get; set; }

        // ─── Grupo 3. Validación IA ────────────────────────────────────────

        [NinjaScriptProperty]
        [Display(Name = "Mostrar flechas Tipo 2 (CloudPullback)",
                 Description = "Dibuja flechas lima/magenta cuando el precio toca la nube sin cruzar",
                 Order = 1, GroupName = "3. Validación IA")]
        public bool ShowType2Arrows { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Activar validación IA",
                 Description = "Llama a Claude/OpenAI para clasificar cada señal Tipo 2 antes de mostrar la flecha",
                 Order = 2, GroupName = "3. Validación IA")]
        public bool EnableAIValidation { get; set; }

        [NinjaScriptProperty]
        [System.ComponentModel.TypeConverter(typeof(STCIAProviderConverter))]
        [Display(Name = "Proveedor de IA",
                 Description = "Claude (Anthropic) u OpenAI",
                 Order = 3, GroupName = "3. Validación IA")]
        public string AIProvider { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "API Key",
                 Description = "Clave de API del proveedor seleccionado",
                 Order = 4, GroupName = "3. Validación IA")]
        public string AIApiKey { get; set; }

        [NinjaScriptProperty]
        [Range(0.30, 0.99)]
        [Display(Name = "Confianza mínima IA",
                 Description = "Umbral mínimo de confianza para mostrar la señal como aprobada (0.60 = 60%)",
                 Order = 5, GroupName = "3. Validación IA")]
        public double AIMinConfidence { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Activar alertas de sonido",
                 Description = "Emite un beep de NT8 al detectar señales Tipo 1 y Tipo 2",
                 Order = 6, GroupName = "3. Validación IA")]
        public bool EnableAlerts { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Mostrar dashboard en chart",
                 Description = "Panel en esquina superior derecha con dirección de nube, última señal y decisión de IA",
                 Order = 7, GroupName = "3. Validación IA")]
        public bool ShowDashboard { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Filtro confluencia M15",
                 Description = "Solo muestra señales Tipo 2 si la EMA de 20 períodos en M15 está alineada con la dirección",
                 Order = 8, GroupName = "3. Validación IA")]
        public bool UseM15Confluence { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Filtro horario de calidad",
                 Description = "Solo muestra señales en 10:00–11:30 y 14:00–15:30 (hora local del chart). Bloquea apertura caótica y mediodía de bajo volumen.",
                 Order = 9, GroupName = "3. Validación IA")]
        public bool UseTimeFilter { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Log señales rechazadas (CSV)",
                 Description = "Guarda en Documentos\\NinjaTrader 8\\STC_rechazadas_YYYYMMDD.csv cada señal bloqueada por horario, M15 o IA",
                 Order = 10, GroupName = "3. Validación IA")]
        public bool LogRejectedSignals { get; set; }

        // ─── Grupo 4. Niveles de Entrada ──────────────────────────────────

        [NinjaScriptProperty]
        [Display(Name = "Mostrar niveles Entrada/Stop/TP",
                 Description = "Dibuja en el chart las líneas de entrada, stop loss y objetivos al detectar cada señal",
                 Order = 1, GroupName = "4. Niveles de Entrada")]
        public bool ShowEntryLevels { get; set; }

        [NinjaScriptProperty]
        [Range(1, 30)]
        [Display(Name = "Buffer stop (ticks)",
                 Description = "Ticks por debajo del mínimo (LONG) o encima del máximo (SHORT) para calcular el stop loss",
                 Order = 2, GroupName = "4. Niveles de Entrada")]
        public int LevelStopBufferTicks { get; set; }

        [NinjaScriptProperty]
        [Range(1.0, 10.0)]
        [Display(Name = "Ratio TP1 (múltiplo de riesgo)",
                 Description = "TP1 = distancia_stop × este_valor  (2.0 = 2R, mínimo 2:1)",
                 Order = 3, GroupName = "4. Niveles de Entrada")]
        public double LevelTP1Ratio { get; set; }

        [NinjaScriptProperty]
        [Range(1.0, 20.0)]
        [Display(Name = "Ratio TP2 (múltiplo de riesgo)",
                 Description = "TP2 = distancia_stop × este_valor  (4.0 = 4R, extensión de tendencia)",
                 Order = 4, GroupName = "4. Niveles de Entrada")]
        public double LevelTP2Ratio { get; set; }

        // ─── Grupo 5. VWAP y Sesión (sin [NinjaScriptProperty] — no altera el factory) ──

        [Display(Name = "Mostrar VWAP intradiario",
                 Description = "Línea amarilla punteada con el VWAP calculado desde el inicio de la sesión",
                 Order = 1, GroupName = "5. VWAP y Sesión")]
        public bool ShowVWAP { get; set; }

        [Display(Name = "Valor del tick ($)",
                 Description = "Valor monetario de 1 tick del instrumento. MNQ=$2 | NQ=$20 | MES=$1.25 | ES=$12.50",
                 Order = 2, GroupName = "5. VWAP y Sesión")]
        public double TickValue { get; set; }

        [Range(0, 23)]
        [Display(Name = "Hora de inicio de sesión (reset VWAP)",
                 Description = "Hora local del chart en que inicia la sesión Globex. CME futuros US = 18 (6 PM ET). Para VWAP solo RTH usar 9.",
                 Order = 3, GroupName = "5. VWAP y Sesión")]
        public int VWAPSessionResetHour { get; set; }

        // ─── Grupo 7. Filtro de Mercado (sin [NinjaScriptProperty] — no altera el factory) ──
        // Solo afecta las flechas/alertas del indicador. STCFollower aplica su
        // propio filtro (mismos cálculos, parámetros de la estrategia).

        [Display(Name = "Filtrar precio alejado de la nube",
                 Description = "No dibuja flechas cuando el cierre está demasiado lejos del borde de la nube en la dirección de la señal",
                 Order = 1, GroupName = "7. Filtro de Mercado")]
        public bool UseMarketFilter { get; set; }

        [Range(0.1, 20.0)]
        [Display(Name = "Extensión máx. desde la nube (× ATR)",
                 Description = "Distancia del cierre al borde de la nube, en múltiplos del ATR(50). Por encima = precio demasiado alejado",
                 Order = 2, GroupName = "7. Filtro de Mercado")]
        public double MktMaxExtensionATR { get; set; }

        // ─── Grupo 8. BigFlow (sin [NinjaScriptProperty] — no altera el factory) ──
        // Solo afecta las flechas/alertas del indicador en el chart. Hospedado en
        // STCFollower no se usa: la estrategia aplica su propio filtro BigFlow.

        [Display(Name = "Filtrar por niveles BigFlow (GammaContext)",
                 Description = "No dibuja la flecha si hay un nivel BigFlow en contra más cerca que el espacio mínimo. Requiere GammaContext v1.5+ con licencia; en histórico, Tick Replay.",
                 Order = 1, GroupName = "8. BigFlow (GammaContext)")]
        public bool UseBigFlowFilter { get; set; }

        [Range(0.1, 5.0)]
        [Display(Name = "Espacio mínimo hasta el nivel (× riesgo)",
                 Description = "1.0 = el nivel BigFlow en contra debe estar al menos a 1 vez la distancia al stop (equivale al TP1 de STCFollower).",
                 Order = 2, GroupName = "8. BigFlow (GammaContext)")]
        public double BigFlowRoomRisk { get; set; }

        [Display(Name = "Modo ConsistentBidAsk (apagado = BigTrades)", Order = 3, GroupName = "8. BigFlow (GammaContext)")]
        public bool BigFlowConsistentBidAsk { get; set; }

        [Range(1, 100000)]
        [Display(Name = "Volumen mínimo de burbuja", Order = 4, GroupName = "8. BigFlow (GammaContext)")]
        public int BigFlowMinVolume { get; set; }

        [Range(1, 60000)]
        [Display(Name = "Ventana de agregación (ms)", Order = 5, GroupName = "8. BigFlow (GammaContext)")]
        public int BigFlowAggWindowMs { get; set; }

        [Range(1, 1000)]
        [Display(Name = "Barras para extremo", Order = 6, GroupName = "8. BigFlow (GammaContext)")]
        public int BigFlowExtremeBars { get; set; }

        [Range(0, 1000)]
        [Display(Name = "Tolerancia de extremo (ticks)", Order = 7, GroupName = "8. BigFlow (GammaContext)")]
        public int BigFlowExtremeTolTicks { get; set; }

        [Display(Name = "Licencia (vacío = la del GEX Panel)", Order = 8, GroupName = "8. BigFlow (GammaContext)")]
        public string BigFlowLicenseKey { get; set; }

        // ─── Accessor del plot VWAP ────────────────────────────────────────
        [Browsable(false)]
        [XmlIgnore]
        public Series<double> VWAPLine => Values[2];

        // ─── Grupo 6. Filtro de Tendencia ──────────────────────────────────
        // ADXPeriod/ADXMinTrend SÍ son [NinjaScriptProperty]: el host (STCFollower)
        // los pasa por el factory para que el régimen mostrado en el dashboard
        // del indicador coincida con el umbral real que usa el filtro de entrada,
        // en vez de quedarse fijo en el default sin importar cómo se calibre
        // la estrategia por instrumento.

        [Display(Name = "Mostrar régimen (rango/tendencia)",
                 Description = "Agrega al dashboard si el mercado está en tendencia o en rango, según ADX",
                 Order = 1, GroupName = "6. Filtro de Tendencia")]
        public bool ShowTrendRegime { get; set; }

        [NinjaScriptProperty]
        [Range(1, 50)]
        [Display(Name = "Período ADX",
                 Description = "Período del ADX usado para clasificar el régimen de mercado",
                 Order = 2, GroupName = "6. Filtro de Tendencia")]
        public int ADXPeriod { get; set; }

        [NinjaScriptProperty]
        [Range(1, 100)]
        [Display(Name = "Umbral ADX (mín. para tendencia)",
                 Description = "Por debajo de este valor se considera mercado en rango",
                 Order = 3, GroupName = "6. Filtro de Tendencia")]
        public int ADXMinTrend { get; set; }
    }
}
