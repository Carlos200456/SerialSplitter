using System;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace SerialSplitter
{
    // Calculo de dosis (mGy), el mismo de Pimax_DUE_GUI, para los equipos de fluoro y cine que usan
    // SerialSplitter en vez de la consola. SerialSplitter no muestra la dosis: la calcula y le manda al
    // DRA.XA la tecnica y la dosis de cada adquisicion; el DRA la pone en el header DICOM, la suma al
    // estudio (tabla StudyDose) y la muestra.
    //
    //   Dosis = YKvp * mAs * (DF/DP)^2, con YKvp = A*kV^2 + B*kV + C
    //   RAD:   un disparo, mAs = mA x ms programados (/1000 por la calibracion, como en Pimax)
    //   Cine:  la de un pulso (mA x ms de cine) por los pulsos contados de la NanoIF ("*")
    //   Fluoro: tasa en mG/min muestreada a 1 Hz e integrada mientras el generador esta en FLC/FLP
    //
    // Constantes en <Dose> de Config_DUE_IF.xml:
    //   <Dose> A="0.0054" B="0.5799" C="-21.393" DF="1.00" DP="1.00" PPS="12" </Dose>
    // PPS se reemplaza por los FPS que manda el DRA (YU##).
    //
    // Al DRA (UDP 45001, formato SimpleUDP UTF-32LE sin '\n', igual que Pimax_DUE_GUI):
    //   "XRAY R KV70 MA200 MS100 D0.1234 N1"   placa RAD
    //   "XRAY C KV70 MA200 MS12 D2.5000 N45"   run de cine (ms por pulso, N = pulsos)
    //   "XRAY F KV60 MA2.5 T12.3 D0.8000"      fin de una fluoro (T = segundos de emision)
    // Del DRA (UDP 45000, ReadUPD_Data): "DOSE 12.3456" = total del estudio que acaba de cargar.
    public partial class Form1
    {
        private const int UdpXRayDRAPort = 45001;

        double DoseA = 0.0054, DoseB = 0.5799, DoseC = -21.393;   // defaults = HFS601 (Config_DUE_GUI.xml de Pimax)
        double DoseDF = 1.0, DoseDP = 1.0;                          // distancia de medicion y distancia real al paciente (m)
        double DosePPS = 12;                                        // pulsos por segundo de Fluoro P (lo pisa el YU del DRA)

        // Estado del generador visto por la dosis. Se lleva aparte de los TextBox porque durante los
        // rayos ShowDataReduced no actualiza la mayoria.
        string doseKvSet = "", doseMaSet = "", doseMsRad = "", doseMsCine = "";
        string doseKvP = "", doseKvN = "";
        string doseSKv = "", doseSmARaw = "", doseMsFluoro = "";
        string doseMAReal = "";             // mA medidos (RmA:) o "RUN" tras un run de cine (CINE)
        string doseEstado = "";             // ultimo ET: (FLC, FLP, CINE, IDLE...)
        int doseFLMode = 0;                 // FT: 0 sin fluoro, 1 continua, 2 pulsada
        bool doseModoCine = false;          // RD: 3

        bool doseNanoCine = false;          // entre CineOn y el proximo FluoroOn de la NanoIF
        int dosePulsosCine = 0;             // "*" de la NanoIF desde el ultimo CineOn

        bool doseFluoroEnCurso = false;
        DateTime doseUltimoMsg = DateTime.MinValue;
        const double DoseFluoroTimeoutSeg = 5.0;   // sin mensajes del generador, se da la fluoro por cortada
        readonly Stopwatch doseFluoroWatch = new Stopwatch();   // emision de la fluoro en curso
        readonly Stopwatch doseWatch = new Stopwatch();         // tiempo desde la ultima integracion
        double doseRate = 0;                // mG/min de la ultima muestra (1 Hz)
        double doseFluoroSesion = 0;        // mG de la fluoro en curso
        double doseTotal = 0;               // mG del estudio (solo para el log; el total que vale es el del DRA)
        int doseTic = 0;                    // ticks de 100 ms hasta la proxima muestra

        private void LeerConfigDosis(string s1)
        {
            foreach (Match mt in Regex.Matches(s1, "(\\w+)\\s*=\\s*\"([^\"]*)\""))
            {
                if (!double.TryParse(mt.Groups[2].Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                {
                    logger.LogWarning("Config_DUE_IF.xml: <Dose> " + mt.Groups[1].Value + " invalido");
                    continue;
                }
                switch (mt.Groups[1].Value)
                {
                    case "A": DoseA = v; break;
                    case "B": DoseB = v; break;
                    case "C": DoseC = v; break;
                    case "DF": if (v > 0) DoseDF = v; break;
                    case "DP": if (v > 0) DoseDP = v; break;
                    case "PPS": if (v > 0) DosePPS = v; break;
                }
            }
        }

        private static bool ParseD(string s, out double v)
        {
            s = (s ?? "").Trim();
            return double.TryParse(s, NumberStyles.Float, CultureInfo.CurrentCulture, out v) ||
                   double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);
        }

        // Hilo de UI: cada linea del generador, desde ShowData3 o ShowDataReduced.
        private void DosisDesdeGenerador(string line)
        {
            if (string.IsNullOrEmpty(line) || line.Length < 4) return;
            doseUltimoMsg = DateTime.UtcNow;
            string val = line.Substring(4).Trim();
            try
            {
                switch (line.Substring(0, 4))
                {
                    case "Kv: ": doseKvSet = val; break;
                    case "mA: ": doseMaSet = val; break;
                    // En CINE el generador manda en ms: el T_Cine (log tras el disparo): no pisar los ms de RAD
                    case "ms: ": if (doseModoCine) doseMsCine = val; else doseMsRad = val; break;
                    case "mc: ": doseMsCine = val; break;
                    case "Kv+:": doseKvP = val; break;
                    case "Kv-:": doseKvN = val; break;
                    case "SKv:": doseSKv = val; break;
                    case "SmA:": doseSmARaw = val; break;
                    case "mf: ": doseMsFluoro = val; break;
                    case "FT: ": int.TryParse(val, out doseFLMode); break;
                    case "RD: ": doseModoCine = (val == "3"); break;
                    case "CINE": doseMAReal = val; break;     // "CINERUN": fin de un run de cine, antes del LOG:
                    case "RmA:":
                        if (ParseD(val, out double mARead))
                        {
                            if (doseEstado == "FLC")
                                doseMAReal = (mARead / 20).ToString("0.0", CultureInfo.InvariantCulture);   // fluoro continua: mA del tubo = lectura / 20
                            else if (ParseD(doseMaSet, out double mASet))
                                doseMAReal = ((int)(mARead * mASet) / 1000).ToString(CultureInfo.InvariantCulture);
                        }
                        else doseMAReal = "";
                        break;
                    case "ET: ":
                        doseEstado = val;
                        SetFluoroEmitiendo(val == "FLC" || val == "FLP");
                        break;
                    case "LOG:":
                        DosisFinDeDisparo();
                        break;
                }
            }
            catch (Exception ex)
            {
                logger.LogError("Dosis: error procesando '" + line.Trim() + "': " + ex.Message);
            }
        }

        // Hilo de UI: cada linea de la NanoIF (ShowData2). Cuenta los pulsos de cine.
        private void DosisDesdeNanoIF(string line)
        {
            if (line.Contains("*"))
            {
                // Se cuenta mientras doseNanoCine siga en true, asi un "*" que llega despues del CineOff no se pierde
                if (doseNanoCine) dosePulsosCine++;
                return;
            }
            if (line.Contains("CineOn"))
            {
                doseNanoCine = true;
                dosePulsosCine = 0;
            }
            else if (line.Contains("FluoroOn"))
            {
                doseNanoCine = false;
            }
        }

        // Cualquier hilo: linea del DRA hacia la NanoIF. El YU## (FPS de la fluoro) reemplaza al PPS fijo.
        private void DosisDesdeDRA(string line)
        {
            if (line.StartsWith("YU", StringComparison.Ordinal) && int.TryParse(line.Substring(2).Trim(), out int fps) && fps >= 1 && fps <= 30)
                PostToUI(() => DosePPS = fps);
        }

        // Hilo de UI (ReadUPD_Data): "DOSE 12.3456", total del estudio que el DRA acaba de cargar
        private void FijarDosisDesdeDRA(string s)
        {
            if (!double.TryParse(s.Substring(5).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double mGy) || mGy < 0) return;
            logger.LogInfo("DRA: estudio cargado, dosis acumulada " + mGy.ToString("0.000", CultureInfo.InvariantCulture) +
                           " mG (antes " + doseTotal.ToString("0.000", CultureInfo.InvariantCulture) + " mG)");
            doseTotal = mGy;
        }

        // mA programados de fluoro: en Fluoro C el generador los manda en decimas
        private string SmAProgramado()
        {
            if (doseFLMode == 1 && int.TryParse(doseSmARaw, out int decimas))
                return (decimas / 10.0).ToString("0.0", CultureInfo.InvariantCulture);
            return doseSmARaw;
        }

        // Dosis instantanea en mG/min. kV siempre los seteados; mA medidos en Fluoro C (si no hay, los seteados) y seteados en Fluoro P.
        private double CalcularDosisMGmin()
        {
            if (!ParseD(doseSKv, out double kV) || kV <= 0) return 0;

            double mA;
            if (doseFLMode == 2)
            {
                if (!ParseD(SmAProgramado(), out mA)) return 0;
            }
            else if (!ParseD(doseMAReal, out mA) || mA <= 0)
            {
                if (!ParseD(SmAProgramado(), out mA)) return 0;
            }

            double mAsMin;
            if (doseFLMode == 2)
            {
                if (!ParseD(doseMsFluoro, out double ms)) return 0;
                mAsMin = mA * (ms / 1000.0) * DosePPS * 60.0 / 1000.0;   // Fluoro P: dosis por pulso como en el disparo (mAs/1000) x pulsos/s x 60
            }
            else
            {
                mAsMin = mA * 60.0 / 1000.0;                          // Fluoro C: igual que el disparo (mA x ms/1000 /1000) con 60000 ms por minuto
            }

            double yKvp = DoseA * kV * kV + DoseB * kV + DoseC;
            if (yKvp < 0) yKvp = 0;
            double k = DoseDF / DoseDP;
            return yKvp * mAsMin * k * k;
        }

        // Dosis de un disparo en mG: YKvp * mAs * (DF/DP)^2 * pulsos. Devuelve -1 si no se pudo calcular.
        private double CalcularDosisDisparo(double kV, double mAs, int pulsos)
        {
            if (kV <= 0 || mAs <= 0 || pulsos <= 0) return -1;
            double yKvp = DoseA * kV * kV + DoseB * kV + DoseC;
            if (yKvp < 0) yKvp = 0;
            double k = DoseDF / DoseDP;
            return yKvp * mAs / 1000.0 * k * k * pulsos;   // mAs del generador; la calibracion da el valor 1000 veces menor
        }

        // LOG: del generador = fin de un disparo RAD o de un run de cine (si antes llego CINERUN)
        private void DosisFinDeDisparo()
        {
            // kV medidos (Kv+ + Kv-); si los programados se apartan mas de 5% de ellos se toman los programados
            ParseD(doseKvSet, out double kvSet);
            double kvr = (ParseD(doseKvP, out double kp) && ParseD(doseKvN, out double kn)) ? kp + kn : 0;
            if (kvSet < kvr * 0.95 || kvSet > kvr * 1.05) kvr = kvSet;

            string msProg = doseModoCine ? doseMsCine : doseMsRad;
            double mAs = (ParseD(doseMaSet, out double mA) && ParseD(msProg, out double ms)) ? mA * ms / 1000.0 : 0;

            bool cine = doseMAReal == "RUN";
            int pulsos = 1;
            if (cine)
            {
                pulsos = dosePulsosCine;
                dosePulsosCine = 0;
                doseMAReal = "";
                if (pulsos <= 0) logger.LogWarning("Run de cine sin pulsos de la NanoIF: no se calcula la dosis");
            }

            double dosis = CalcularDosisDisparo(kvr, mAs, pulsos);
            if (dosis >= 0)
            {
                doseTotal += dosis;
                logger.LogInfo((cine ? "Dosis del run (" + pulsos + " pulsos): " : "Dosis del disparo: ") +
                               dosis.ToString("0.000", CultureInfo.InvariantCulture) + " mG, acumulado: " +
                               doseTotal.ToString("0.0", CultureInfo.InvariantCulture) + " mG");
            }
            AvisarDisparoAlDRA(cine ? "C" : "R", doseKvSet, doseMaSet, msProg, dosis, pulsos);
        }

        // Solo actua en los flancos de FLC/FLP
        private void SetFluoroEmitiendo(bool emitiendo)
        {
            if (emitiendo == doseFluoroEnCurso) return;

            if (emitiendo)
            {
                doseFluoroWatch.Restart();
                doseWatch.Restart();
                doseTic = 0;
                doseRate = 0;
                doseFluoroSesion = 0;
                doseMAReal = "";        // que no quede la lectura de mA de un disparo anterior
            }
            else
            {
                IntegrarDosis();        // ultimo tramo parcial, hasta que se corto la emision
                doseRate = 0;
                doseWatch.Reset();
                doseFluoroWatch.Stop();
                logger.LogInfo("Dosis de la fluoro: " + doseFluoroSesion.ToString("0.000", CultureInfo.InvariantCulture) +
                               " mG en " + doseFluoroWatch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) +
                               " s, acumulado: " + doseTotal.ToString("0.0", CultureInfo.InvariantCulture) + " mG");
                // Al DRA, que la suma al total del estudio (la fluoro no se graba)
                AvisarDisparoAlDRA("F", doseSKv, SmAProgramado(),
                                   doseFluoroWatch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture), doseFluoroSesion, 0);
            }
            doseFluoroEnCurso = emitiendo;
        }

        // Suma lo irradiado desde la ultima integracion, con la tasa de la ultima muestra
        private void IntegrarDosis()
        {
            if (!doseWatch.IsRunning) return;
            double tramo = doseRate * doseWatch.Elapsed.TotalSeconds / 60.0;
            doseTotal += tramo;
            doseFluoroSesion += tramo;
            doseWatch.Restart();
        }

        // Cada 100 ms (f_Tick): muestrea e integra la tasa a 1 Hz
        private void RefrescarDosis()
        {
            // Si se cae el enlace con el generador durante una fluoro nadie la corta: se corta por timeout
            if (doseFluoroEnCurso && (DateTime.UtcNow - doseUltimoMsg).TotalSeconds > DoseFluoroTimeoutSeg)
            {
                logger.LogWarning("Sin mensajes del generador por mas de " + DoseFluoroTimeoutSeg + " s con fluoro activa: se corta la dosis");
                SetFluoroEmitiendo(false);
            }

            doseTic += 1;
            if (doseTic < 10) return;
            doseTic = 0;
            if (doseFluoroEnCurso)
            {
                doseRate = CalcularDosisMGmin();
                IntegrarDosis();
            }
        }

        private void AvisarDisparoAlDRA(string tipo, string kV, string mA, string tiempo, double dosis, int pulsos)
        {
            CultureInfo ci = CultureInfo.InvariantCulture;
            string s = "XRAY " + tipo + " KV" + (kV ?? "").Trim() + " MA" + (mA ?? "").Trim().Replace(',', '.');
            s += (tipo == "F") ? " T" + tiempo : " MS" + (tiempo ?? "").Trim();
            if (dosis >= 0) s += " D" + dosis.ToString("0.0000", ci);
            if (pulsos > 0) s += " N" + pulsos.ToString(ci);
            logger.LogInfo("Al DRA: " + s);
            try
            {
                using (UdpClient c = new UdpClient())
                {
                    byte[] b = Encoding.UTF32.GetBytes(s);
                    c.Send(b, b.Length, new IPEndPoint(IPAddress.Loopback, UdpXRayDRAPort));
                }
            }
            catch (Exception)
            {
                // Sin DRA escuchando no pasa nada: el UDP se pierde
            }
        }
    }
}
