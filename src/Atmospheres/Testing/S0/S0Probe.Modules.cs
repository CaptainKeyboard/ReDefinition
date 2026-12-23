using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.GameWeather;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Core;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // THE START AFTER THE OLD CLOUDS WENT (branch old-out; start k20n, S0Cells.K20n): the weather as a module of its own, and that nothing of the
    // rest of the mod went with the old clouds. Its own cells beside those of the other starts:
    //   mod.settings   the Space Center: the settings file of the install as it stands (an old one still holds the removed keys) against the
    //                  values the game took from it, the settings window opened with every group unfolded and a picture of it;
    //   mod.effects    a storm core forced within 15 km of the pod, precipitation level 1: the rain shaft, the cloud water the lamps read, flashes;
    //   mod.eve        the cloud source EVE: EVE's layers are taken, the dome field draws nothing, THE WEATHER RUNS ON; then ReDefinition again;
    //   log.*          counted over the whole start (S0LogWatch): module failures, our exceptions, missing shaders, the weather host's lines.
    internal sealed partial class S0Probe
    {
        private S0LogWatch logWatch;

        private void WatchLog()
        {
            if (logWatch != null) return;
            logWatch = new S0LogWatch();
            Application.logMessageReceivedThreaded += OnLog;
        }

        private void OnLog(string line, string stack, LogType type)
        {
            // the probe's own rows repeat what it reads (the first counted lines among them)
            if (line != null && line.IndexOf("ATMORESULT", StringComparison.Ordinal) >= 0) return;
            logWatch.Add(line, stack, type == LogType.Exception || type == LogType.Assert);
        }

        // once, at the end of the scenario
        private void LogRows()
        {
            if (logWatch == null) return;
            Application.logMessageReceivedThreaded -= OnLog;
            Emit("S0.log.module_failures", logWatch.ModuleFailures);
            Emit("S0.log.our_exceptions", logWatch.OurExceptions);
            Emit("S0.log.shader_failures", logWatch.ShaderFailures);
            Emit("S0.log.weather_failures", logWatch.WeatherFailures);
            Emit("S0.log.weather_in_order", logWatch.WeatherInOrder);
            Emit("S0.log.game_reset_lines", logWatch.GameResetLines);
            EmitText("S0.log.first", logWatch.First);
            Emit("S0.weather.second_tries", WeatherHost.SecondTries);
            Emit("S0.weather.body_rebinds", WeatherHost.BodyRebinds);
        }

        // --- the settings ----------------------------------------------------------------------------------------------------------------------

        // keys of the old clouds that an old file holds (four of the 44; AtmospheresSettingsTests has them all)
        private static readonly string[] RemovedKeys = { "cloudShadows", "spaceAirLevel", "volumeSteps", "lightningCloudFlash" };

        // THE PLAYER'S FILE AS THE START FOUND IT, read when the probe is made: the first tick of QualityProfileModule writes the file again with
        // the tier's row and without the removed keys (k20n 20261223-205029 read the new file and compared the values with themselves)
        private readonly string[] settingsFileAtStart = SettingsFileAtStart();

        private static string[] SettingsFileAtStart()
        {
            try
            {
                string path = ModFolder.PluginFile(AtmospheresSettings.Mod, AtmospheresSettings.FileName);
                return IsActive(Environment.GetCommandLineArgs(), Series) && File.Exists(path) ? File.ReadAllLines(path) : new string[0];
            }
            catch (Exception)
            {
                return new string[0];
            }
        }

        private IEnumerable<ProbeWait> ModuleSettingsCell(string p)
        {
            var file = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string line in settingsFileAtStart)
            {
                int eq = line.IndexOf('=');
                if (eq > 0) file[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            int old = 0, compared = 0, differ = 0;
            foreach (string key in RemovedKeys)
                if (file.ContainsKey(key)) old++;
            var names = new List<string>();
            foreach (SettingDef def in AtmospheresSettings.Definitions)
            {
                string text;
                // the start's own pins stand over the file (-atmoSet, Preconditions)
                if (def.Key == AtmospheresSettings.Keys.WeatherEffects || def.Key == AtmospheresSettings.Keys.CloudSource || def.Key == AtmospheresSettings.Keys.OwnClouds) continue;
                // the quality tier's own keys: written by its row at the first tick, whatever the file held
                if (Array.IndexOf(TierRows.SetKeys, def.Key) >= 0) continue;
                if (!file.TryGetValue(def.Key, out text)) continue;
                compared++;
                string now = def.Kind == SettingKind.Text ? AtmospheresSettings.Text(def.Key) : def.Format(AtmospheresSettings.Number(def.Key));
                double a, b;
                bool same = string.Equals(now, text, StringComparison.OrdinalIgnoreCase)
                            || (double.TryParse(now, NumberStyles.Float, CultureInfo.InvariantCulture, out a)
                                && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out b) && Math.Abs(a - b) <= 1e-6 * Math.Max(1.0, Math.Abs(b)));
                if (same) continue;
                differ++;
                if (names.Count < 8) names.Add(def.Key + " " + text + " -> " + now);
            }
            Emit(p + "removed_keys_in_file", old);
            Emit(p + "values_compared", compared);
            Emit(p + "values_lost", differ);
            Row(p + "values_lost_list", names.Count == 0 ? "none" : string.Join(", ", names.ToArray()));
            int removedRows = 0;
            foreach (string key in RemovedKeys)
                if (AtmospheresSettings.Definition(key) != null) removedRows++;
            Emit(p + "removed_rows", removedRows);

            var window = new SettingsWindow(WindowModel.ForGame());
            foreach (string category in window.Model.Categories()) SettingsWindow.SetOpen(category, true);
            window.Show();
            foreach (ProbeWait w in scenes.WaitFor(() => window.IsOpen && window.Root != null, 10.0)) yield return w;
            Emit(p + "window_opened", scenes.Waited);
            if (!scenes.Waited) yield break;
            yield return ProbeWait.Frames(45);
            // the window in the picture, so without the hidden interface of Picture()
            Directory.CreateDirectory(Folder());
            string name = start + "-" + p.Substring("S0.cell.".Length).TrimEnd('.') + "-window.png";
            ScreenCapture.CaptureScreenshot(Path.Combine(Folder(), name));
            cellPictures.Add(name);
            Row(p + "picture.window", name);
            yield return ProbeWait.Frames(5);
            window.Close();
            yield return ProbeWait.Frames(5);
            Emit(p + "window_closed", !window.IsOpen);
        }

        // --- the effects -----------------------------------------------------------------------------------------------------------------------

        // One deep storm core in the middle of the window whatever place it is asked for, and a field of cells for the lightning; everything
        // else is the game's own field.
        private sealed class ForcedStorm : IWeatherField, ICellSource
        {
            private readonly IWeatherField inner;
            internal ForcedStorm(IWeatherField inner) { this.inner = inner; }

            public bool Sample(int bodyIndex, double latDeg, double lonDeg, double altM, double ut, out WeatherSample sample)
            {
                return inner.Sample(bodyIndex, latDeg, lonDeg, altM, ut, out sample);
            }

            public bool GetMap(int bodyIndex, WeatherMapKind kind, double ut, WeatherMap target) { return inner.GetMap(bodyIndex, kind, ut, target); }

            // the storm cell of RainShaftTests: 5 x 5 cells of 29.5 km and 14 levels of 750 m, the middle column deep
            public bool FillWindow(int bodyIndex, double centreLatDeg, double centreLonDeg, double radiusKm, double ut, WeatherWindow w)
            {
                w.Resize(5, 5, 14);
                w.SpacingHorizontalM = 29500f;
                w.SpacingVerticalM = 750f;
                w.OriginAltM = 375f;
                w.CentreLatDeg = centreLatDeg;
                w.CentreLonDeg = centreLonDeg;
                w.RadiusKm = radiusKm;
                w.BodyIndex = bodyIndex;
                w.Ut = ut;
                Array.Clear(w.CloudWater, 0, w.CloudWater.Length);
                Array.Clear(w.Updraft, 0, w.Updraft.Length);
                for (int iz = 0; iz < 14; iz++)
                {
                    float alt = 375f + iz * 750f;
                    if (alt < 1100f || alt > 9000f) continue;
                    w.CloudWater[w.Index(2, 2, iz)] = 1.2f;
                    w.Updraft[w.Index(2, 2, iz)] = 22f;
                }
                return true;
            }

            public bool Sample(double latRad, double lonRad, double ut, out CellSample sample)
            {
                sample = new CellSample { Strength = 0.9f, Level01 = 1f, TopM = 9000f, Coverage = 0.95f };
                return true;
            }

            public void Advance(double budgetMs) { inner.Advance(budgetMs); }
            public long Version { get { return inner.Version; } }
            public long DefinitionId { get { return inner.DefinitionId; } }
            public bool ThreadSafe { get { return inner.ThreadSafe; } }
            public double StepSeconds { get { return inner.StepSeconds; } }
            public FieldReadiness Readiness { get { return inner.Readiness; } }
        }

        private IEnumerable<ProbeWait> ModuleEffectsCell(S0View view, string p)
        {
            foreach (ProbeWait w in PlaceView(view)) yield return w;
            SetSetting(AtmospheresSettings.Keys.WeatherEffects, 1.0);
            foreach (ProbeWait w in scenes.WaitFor(() => !(WeatherHub.Field is NullField) && WeatherHub.Field.Readiness == FieldReadiness.Ready, 60.0)) yield return w;
            Emit(p + "field_ready", scenes.Waited);
            if (!scenes.Waited)
            {
                SetSetting(AtmospheresSettings.Keys.WeatherEffects, 0.0);
                yield break;
            }
            IWeatherField own = WeatherHub.Field;
            var storm = new ForcedStorm(own);
            LightningModule lightning = LightningModule.Current;
            try
            {
                WeatherHub.Field = storm;
                SetSetting(AtmospheresSettings.Keys.ForceLevel, 1.0);
                foreach (ProbeWait w in scenes.WaitFor(() => WeatherHooks.View.Active && WeatherHooks.View.Level > 0.9f, 30.0)) yield return w;
                Emit(p + "level", WeatherHooks.View.Level);
                int flashes = lightning != null ? lightning.Spawned : 0;
                if (lightning != null)
                {
                    LightningSwitches.Manual = true;
                    LightningSwitches.Enabled = true;
                    lightning.ForcedSource = storm;
                }
                // the largest cloud water the lamps' medium reads round the pod, and the shafts on the screen
                float water = 0f;
                int shafts = 0;
                double end = Elapsed + 25.0;
                while (Elapsed < end)
                {
                    Vessel v = GameGlobals.ActiveVessel;
                    if (v != null)
                    {
                        Vector3 up = (Vector3)(v.GetWorldPos3D() - v.mainBody.position).normalized;
                        Vector3 east = Vector3.Cross(up, v.mainBody.transform.up).normalized, north = Vector3.Cross(up, east);
                        for (int e = -4; e <= 4; e++)
                            for (int n = -4; n <= 4; n++)
                                water = Math.Max(water, RainShafts.DensityAt((Vector3)v.GetWorldPos3D() + east * (e * 3000f) + north * (n * 3000f)));
                    }
                    shafts = Math.Max(shafts, RainShafts.ShaftsShown);
                    yield return ProbeWait.Frames(30);
                }
                Emit(p + "lamp_cloud_water_max", water);
                Emit(p + "rain_shafts_shown", shafts);
                Emit(p + "flashes", lightning != null ? lightning.Spawned - flashes : -1);
                Emit(p + "weather_runs", WeatherModule.Host.Runs);
                foreach (ProbeWait w in Picture(p, "storm")) yield return w;
            }
            finally
            {
                SetSetting(AtmospheresSettings.Keys.ForceLevel, -1.0);
                if (ReferenceEquals(WeatherHub.Field, storm)) WeatherHub.Field = own;
                if (lightning != null) lightning.ForcedSource = null;
                LightningSwitches.Reset();
                SetSetting(AtmospheresSettings.Keys.WeatherEffects, 0.0);
            }
        }

        // --- EVE -------------------------------------------------------------------------------------------------------------------------------

        private IEnumerable<ProbeWait> ModuleEveCell(S0Cell cell, string p)
        {
            Emit(p + "eve_available", EveLayerAccess.Available);
            Emit(p + "eve_render_blocked", EveRenderCompat.Blocked);
            foreach (ProbeWait w in scenes.Place(cell.Id.Replace('.', '_'), cell.PlaceLat, cell.PlaceLon, cell.PlaceAltM, false, S0Views.CameraDistanceM,
                         cell.PlacePitchDeg, cell.PlaceHeadingDeg)) yield return w;
            WeatherHost weather = WeatherModule.Host;
            int started = WeatherHost.GeneratorStarts;
            long drawn = 0;
            try
            {
                SetSetting(AtmospheresSettings.Keys.WeatherEffects, 1.0);
                SetSetting(AtmospheresSettings.Keys.CloudSource, (double)(int)CloudSourceKind.Eve);
                // The painter takes the layers the body's file names; one with EVE's timeSettings is then left to EVE (BindingTracker), as both of the
                // stock pack are. So "taken" is the bar here and "bound" a record
                Func<IList<EveLayer>> taken = () => EveCloudModule.Current != null ? EveCloudModule.Current.CurrentLayers : new EveLayer[0];
                foreach (ProbeWait w in scenes.WaitFor(() => taken().Count > 0, 45.0)) yield return w;
                Emit(p + "layers_taken", taken().Count);
                Emit(p + "layers_bound", EveCloudStats.LayersBound);
                var layers = new List<string>();
                foreach (EveLayer h in taken()) layers.Add(h.Name + (h.LeftReason.Length > 0 ? " left to EVE (" + h.LeftReason + ")" : ""));
                Row(p + "layers", layers.Count == 0 ? "none" : string.Join(", ", layers.ToArray()));
                yield return ProbeWait.Seconds(3.0);
                drawn = S0FieldHost.DrawCount;
                yield return ProbeWait.Seconds(3.0);
                Emit(p + "field_frames_under_eve", S0FieldHost.DrawCount - drawn);
                Emit(p + "field_gate_open_under_eve", S0FieldHost.GateOpen);
                Emit(p + "weather_runs_under_eve", weather.Runs);
                Emit(p + "weather_not_restarted", WeatherHost.GeneratorStarts == started);
                foreach (ProbeWait w in Picture(p, "eve")) yield return w;
            }
            finally
            {
                SetSetting(AtmospheresSettings.Keys.CloudSource, (double)(int)CloudSourceKind.ReDefinition);
                SetSetting(AtmospheresSettings.Keys.WeatherEffects, 0.0);
            }
            MarkDraws();
            foreach (ProbeWait w in scenes.WaitFor(HostDraws, DrawTimeoutS)) yield return w;
            Emit(p + "field_draws_again", scenes.Waited);
            yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            foreach (ProbeWait w in Picture(p, "field")) yield return w;
        }
    }
}
