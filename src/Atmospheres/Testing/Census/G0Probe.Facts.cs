using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // P1-v3 WP1 "facts read" (sections 2.2, 2.3, 4), batched into the G0 start: per atmospheric body the stock facts (radius, sidereal and
    // solar day, axis tilt, orbit, g, atmosphere depth, molar mass, adiabatic index, the ideal gas constant, the solar flux, ocean and oxygen),
    // GetPressure every 100 m, the temperature table (19 latitudes x 1 km steps to the top of the atmosphere x 8 local hours), the equatorial
    // 0 C level in 100 m steps, the tropopause and the scale height derived from them, the temperature curves the body exposes (Jool's zonal
    // profile is its latitude curves), and whether Kopernicus is installed. Sliced to <= 1 ms of game calls per frame.
    //
    // The temperature is GetFullTemperature(altitude, offset) with the offset from GetAtmoThermalStats (RECON.md P1), never
    // GetFullTemperature(Vector3d). The geometry is ThermalProbe's (the product's sampler): the sun direction in the body's equatorial plane,
    // the local hour as the angle of the point from it (0 = noon), so no clock is moved. [VERIFY: the 8 hours stand for the diurnal cycle only
    // where the body has no axial tilt; the tilt row says whether it has one.]
    internal sealed partial class G0Probe
    {
        private static readonly string[] FactBodies = { "Kerbin", "Eve", "Duna", "Laythe", "Jool" };
        private const double FactsSliceMs = 1.0;
        private const int FactLatitudes = 19, FactHours = 8;
        private const double PressureStepM = 100.0, TableStepM = 1000.0, ZeroSearchStepM = 100.0;

        // A static member of a type found by its short name in the loaded assemblies (PhysicsGlobals is reached this way), as a double.
        private static double StaticNumber(string typeName, string member)
        {
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.GetName().Name != "Assembly-CSharp") continue;
                foreach (Type t in G0Reflect.TypesOf(a))
                {
                    if (t.Name != typeName) continue;
                    return ToDouble(StaticValue(t, member));
                }
            }
            return double.NaN;
        }

        private static string CurveText(FloatCurve curve)
        {
            if (curve == null || curve.Curve == null) return "none";
            var sb = new StringBuilder();
            foreach (Keyframe k in curve.Curve.keys) sb.Append(Num(k.time)).Append(':').Append(Num(k.value)).Append(' ');
            return sb.ToString().Trim();
        }

        private IEnumerable<ProbeWait> BodyFactsStep(string phase)
        {
            EmitText("G0.P1.phase", phase + " (" + HighLogic.LoadedScene + ")");
            EmitText("G0.P1.kopernicus", AssemblyLoaded("Kopernicus") ? "present (load point not read by this probe [VERIFY])" : "absent");
            double gasConstant = StaticNumber("PhysicsGlobals", "IdealGasConstant");
            double luminosity = StaticNumber("PhysicsGlobals", "SolarLuminosity");
            double luminosityAtHome = StaticNumber("PhysicsGlobals", "SolarLuminosityAtHome");
            Emit("G0.P1.ideal_gas_constant", gasConstant);
            Emit("G0.P1.solar_luminosity_w", luminosity);
            Emit("G0.P1.solar_flux_at_home_wm2", luminosityAtHome);
            EmitText("G0.P1.solar_flux_method", "SolarLuminosityAtHome x (home's sun distance / body's sun distance)^2, distances from the bodies' positions now");
            string source;
            List<CelestialBody> bodies = Bodies(out source);
            EmitText("G0.P1.bodies_source", source);
            CelestialBody sun = Planetarium.fetch != null ? Planetarium.fetch.Sun : null;
            if (sun == null)
            {
                EmitText("G0.P1.error", "no Planetarium sun in this scene");
                yield break;
            }
            long sliceStart = Stopwatch.GetTimestamp();
            int frames = 0;
            foreach (string name in FactBodies)
            {
                CelestialBody body = bodies.Find(b => b != null && b.bodyName == name);
                string p = "G0.P1." + name + ".";
                if (body == null || !body.atmosphere)
                {
                    EmitText(p + "state", body == null ? "absent" : "no atmosphere");
                    continue;
                }
                var json = new ReconJson().BeginObject().Text("body", name).Text("phase", phase).Text("scene", HighLogic.LoadedScene.ToString());

                // The stock facts.
                double radius = body.Radius, g = body.GeeASL * 9.80665, depth = body.atmosphereDepth;
                double sma = body.orbit != null ? body.orbit.semiMajorAxis : double.NaN, ecc = body.orbit != null ? body.orbit.eccentricity : double.NaN;
                double inclination = body.orbit != null ? body.orbit.inclination : double.NaN;
                double tilt = double.NaN;
                try
                {
                    // [VERIFY] Orbit.GetOrbitNormal is in KSP's swizzled (xzy) frame; swizzled back here before the angle to the spin axis.
                    Vector3d normal = body.orbit.GetOrbitNormal().xzy.normalized;
                    Vector3d axis = ((Vector3d)body.bodyTransform.up).normalized;
                    tilt = Math.Acos(Math.Max(-1.0, Math.Min(1.0, Math.Abs(Vector3d.Dot(normal, axis))))) * 180.0 / Math.PI;
                }
                catch (Exception)
                {
                    tilt = double.NaN;
                }
                double distance = (body.position - sun.position).magnitude;
                // The flux from the flux at home scaled by the inverse square of the distance (fix round 2: PhysicsGlobals.SolarLuminosity
                // read 0 in the Space Center of the full start, SolarLuminosityAtHome 1360); the luminosity form only where the home form
                // cannot be made.
                CelestialBody home = FlightGlobals.GetHomeBody();
                double homeDistance = home != null ? (home.position - sun.position).magnitude : double.NaN;
                double flux = luminosityAtHome > 0 && homeDistance > 0 && distance > 0
                    ? luminosityAtHome * (homeDistance / distance) * (homeDistance / distance)
                    : luminosity > 0 && distance > 0 ? luminosity / (4.0 * Math.PI * distance * distance) : double.NaN;
                double cpDerived = body.atmosphereAdiabaticIndex > 1.0 && body.atmosphereMolarMass > 0 && !double.IsNaN(gasConstant)
                    ? body.atmosphereAdiabaticIndex / (body.atmosphereAdiabaticIndex - 1.0) * gasConstant / body.atmosphereMolarMass : double.NaN;
                Emit(p + "radius_m", radius);
                Emit(p + "sidereal_day_s", body.rotationPeriod);
                Emit(p + "solar_day_s", body.solarDayLength);
                Emit(p + "tidally_locked", body.tidallyLocked);
                Emit(p + "axis_tilt_deg", tilt);
                Emit(p + "orbit_inclination_deg", inclination);
                Emit(p + "orbit_sma_m", sma);
                Emit(p + "orbit_ecc", ecc);
                Emit(p + "g_ms2", g);
                Emit(p + "atmosphere_depth_m", depth);
                Emit(p + "molar_mass_kg_mol", body.atmosphereMolarMass);
                Emit(p + "adiabatic_index", body.atmosphereAdiabaticIndex);
                Emit(p + "cp_derived_j_kgk", cpDerived);
                Emit(p + "solar_flux_wm2", flux);
                Emit(p + "ocean", body.ocean);
                Emit(p + "oxygen", body.atmosphereContainsOxygen);
                json.Number("radiusM", radius).Number("siderealDayS", body.rotationPeriod).Number("solarDayS", body.solarDayLength).Flag("tidallyLocked", body.tidallyLocked)
                    .Number("axisTiltDeg", tilt).Number("orbitInclinationDeg", inclination).Number("orbitSmaM", sma).Number("orbitEcc", ecc).Number("gMs2", g)
                    .Number("gravParameter", body.gravParameter).Number("atmosphereDepthM", depth).Number("molarMassKgMol", body.atmosphereMolarMass)
                    .Number("adiabaticIndex", body.atmosphereAdiabaticIndex).Number("idealGasConstant", gasConstant).Number("cpDerivedJKgK", cpDerived)
                    .Number("sunDistanceM", distance).Number("solarFluxWm2", flux).Flag("ocean", body.ocean).Flag("oxygen", body.atmosphereContainsOxygen)
                    .Number("temperatureSeaLevelK", body.atmosphereTemperatureSeaLevel).Number("pressureSeaLevelKpa", body.atmospherePressureSeaLevel)
                    .Number("temperatureLapseRate", body.atmosphereTemperatureLapseRate);

                // The temperature curves the body exposes (Jool's zonal profile is in its latitude curves).
                json.BeginObject("curves");
                json.Text("atmosphereTemperatureCurve", CurveText(body.atmosphereTemperatureCurve));
                json.Text("atmosphereTemperatureSunMultCurve", CurveText(body.atmosphereTemperatureSunMultCurve));
                json.Text("latitudeTemperatureBiasCurve", CurveText(body.latitudeTemperatureBiasCurve));
                json.Text("latitudeTemperatureSunMultCurve", CurveText(body.latitudeTemperatureSunMultCurve));
                json.Text("axialTemperatureSunBiasCurve", CurveText(body.axialTemperatureSunBiasCurve));
                json.Text("axialTemperatureSunMultCurve", CurveText(body.axialTemperatureSunMultCurve));
                json.Text("eccentricityTemperatureBiasCurve", CurveText(body.eccentricityTemperatureBiasCurve));
                json.Text("atmospherePressureCurve", CurveText(body.atmospherePressureCurve));
                json.EndObject();
                EmitText(p + "latitude_bias_curve", CurveText(body.latitudeTemperatureBiasCurve));
                EmitText(p + "latitude_sun_mult_curve", CurveText(body.latitudeTemperatureSunMultCurve));

                // GetPressure every 100 m.
                var pressureAlt = new List<double>();
                var pressure = new List<double>();
                for (double z = 0.0; z <= depth + 1e-6; z += PressureStepM)
                {
                    pressureAlt.Add(z);
                    pressure.Add(body.GetPressure(z));
                    if ((Stopwatch.GetTimestamp() - sliceStart) * 1000.0 / Stopwatch.Frequency >= FactsSliceMs)
                    {
                        frames++;
                        yield return ProbeWait.Frames(1);
                        sliceStart = Stopwatch.GetTimestamp();
                    }
                }
                Emit(p + "pressure_samples", pressure.Count);
                Emit(p + "surface_pressure_kpa", pressure.Count > 0 ? pressure[0] : double.NaN);
                double scaleP = G0Facts.ScaleHeightFromPressure(pressureAlt, pressure);
                Emit(p + "scale_height_pressure_m", scaleP);
                json.Number("pressureStepM", PressureStepM).Numbers("pressureKpa", ToFloats(pressure), 6);

                // The geometry of ThermalProbe: spin axis, the sun's direction e1 in the equatorial plane, e2 completing it.
                Vector3d ax = ((Vector3d)body.bodyTransform.up).normalized;
                Vector3d e1 = Vector3d.Cross(ax, Vector3d.right);
                if (e1.sqrMagnitude < 1e-6) e1 = Vector3d.Cross(ax, Vector3d.forward);
                e1 = e1.normalized;
                Vector3d e2 = Vector3d.Cross(ax, e1).normalized;

                // The table: 19 latitudes x altitudes in 1 km steps x 8 hours.
                int levels = (int)Math.Floor(depth / TableStepM) + 1;
                var table = new double[FactHours, FactLatitudes, levels];
                int nonFinite = 0, calls = 0;
                string firstError = "";
                for (int h = 0; h < FactHours; h++)
                {
                    double hour = h * 2.0 * Math.PI / FactHours;
                    for (int l = 0; l < FactLatitudes; l++)
                    {
                        double lat = (-90.0 + 10.0 * l) * Math.PI / 180.0;
                        Vector3d up = (ax * Math.Sin(lat) + (e1 * Math.Cos(hour) + e2 * Math.Sin(hour)) * Math.Cos(lat)).normalized;
                        for (int a = 0; a < levels; a++)
                        {
                            double alt = a * TableStepM;
                            double kelvin = double.NaN;
                            try
                            {
                                double offset, emissive, albedo;
                                body.GetAtmoThermalStats(false, sun, e1, Vector3d.Dot(e1, up), up, alt, out offset, out emissive, out albedo);
                                kelvin = body.GetFullTemperature(alt, offset);
                            }
                            catch (Exception e)
                            {
                                if (firstError.Length == 0) firstError = e.GetType().Name + ": " + e.Message;
                            }
                            calls++;
                            if (double.IsNaN(kelvin) || double.IsInfinity(kelvin)) nonFinite++;
                            table[h, l, a] = kelvin;
                            if ((Stopwatch.GetTimestamp() - sliceStart) * 1000.0 / Stopwatch.Frequency >= FactsSliceMs)
                            {
                                frames++;
                                yield return ProbeWait.Frames(1);
                                sliceStart = Stopwatch.GetTimestamp();
                            }
                        }
                    }
                }
                Emit(p + "temperature_samples", calls);
                Emit(p + "temperature_nonfinite", nonFinite);
                EmitText(p + "temperature_first_error", firstError);

                // The equatorial 0 C level, per hour, in 100 m steps.
                var zeroLevels = new List<double>();
                int equator = FactLatitudes / 2;
                for (int h = 0; h < FactHours; h++)
                {
                    double hour = h * 2.0 * Math.PI / FactHours;
                    Vector3d up = (e1 * Math.Cos(hour) + e2 * Math.Sin(hour)).normalized;
                    var zs = new List<double>();
                    var ts = new List<double>();
                    for (double z = 0.0; z <= depth + 1e-6; z += ZeroSearchStepM)
                    {
                        double offset, emissive, albedo;
                        body.GetAtmoThermalStats(false, sun, e1, Vector3d.Dot(e1, up), up, z, out offset, out emissive, out albedo);
                        double k = body.GetFullTemperature(z, offset);
                        zs.Add(z);
                        ts.Add(k);
                        if (k <= G0Facts.ZeroCelsiusK) break;
                        if ((Stopwatch.GetTimestamp() - sliceStart) * 1000.0 / Stopwatch.Frequency >= FactsSliceMs)
                        {
                            frames++;
                            yield return ProbeWait.Frames(1);
                            sliceStart = Stopwatch.GetTimestamp();
                        }
                    }
                    zeroLevels.Add(G0Facts.FirstAtOrBelow(zs, ts, G0Facts.ZeroCelsiusK));
                }
                json.Numbers("zeroCelsiusEquatorByHourM", ToFloats(zeroLevels), 1);
                EmitZero(p, zeroLevels);

                // The profiles derived from the table: the mean over latitudes and hours, and the equator at noon.
                var altitudes = new List<double>();
                var mean = new List<double>();
                var equatorNoon = new List<double>();
                for (int a = 0; a < levels; a++)
                {
                    altitudes.Add(a * TableStepM);
                    double sum = 0.0;
                    int n = 0;
                    for (int h = 0; h < FactHours; h++)
                    {
                        for (int l = 0; l < FactLatitudes; l++)
                        {
                            double v = table[h, l, a];
                            if (double.IsNaN(v) || double.IsInfinity(v)) continue;
                            sum += v;
                            n++;
                        }
                    }
                    mean.Add(n > 0 ? sum / n : double.NaN);
                    equatorNoon.Add(table[0, equator, a]);
                }
                double tropoMean = G0Facts.Tropopause(altitudes, mean), tropoEquator = G0Facts.Tropopause(altitudes, equatorNoon);
                double scaleIdeal = G0Facts.ScaleHeightIdeal(gasConstant, mean.Count > 0 ? mean[0] : double.NaN, body.atmosphereMolarMass, g);
                Emit(p + "surface_t_mean_k", mean.Count > 0 ? mean[0] : double.NaN);
                Emit(p + "tropopause_mean_m", tropoMean);
                Emit(p + "tropopause_equator_noon_m", tropoEquator);
                Emit(p + "scale_height_ideal_surface_m", scaleIdeal);
                Emit(p + "facts_frames", frames);
                json.Number("tropopauseMeanM", tropoMean).Number("tropopauseEquatorNoonM", tropoEquator).Number("scaleHeightPressureM", scaleP)
                    .Number("scaleHeightIdealSurfaceM", scaleIdeal).Number("temperatureNonFinite", nonFinite).Text("temperatureFirstError", firstError)
                    .Text("temperatureMethod", "GetFullTemperature(altitude, offset of GetAtmoThermalStats with the sun in the equatorial plane), ThermalProbe geometry");
                json.Numbers("profileMeanK", ToFloats(mean), 3).Numbers("profileEquatorNoonK", ToFloats(equatorNoon), 3);
                json.Number("tableStepM", TableStepM).Number("latitudeStepDeg", 10).Number("hours", FactHours).BeginArray("tableByHourLatitude");
                for (int h = 0; h < FactHours; h++)
                {
                    for (int l = 0; l < FactLatitudes; l++)
                    {
                        var row = new List<float>(levels);
                        for (int a = 0; a < levels; a++) row.Add((float)table[h, l, a]);
                        json.Numbers(null, row, 3);
                    }
                }
                json.EndArray().EndObject();
                Save(json, "facts-" + name + ".json");
                frames++;
                yield return ProbeWait.Frames(1);
                sliceStart = Stopwatch.GetTimestamp();
            }
        }

        private void EmitZero(string p, List<double> levels)
        {
            double min = double.NaN, max = double.NaN, sum = 0.0;
            int n = 0;
            foreach (double v in levels)
            {
                if (double.IsNaN(v)) continue;
                min = double.IsNaN(min) ? v : Math.Min(min, v);
                max = double.IsNaN(max) ? v : Math.Max(max, v);
                sum += v;
                n++;
            }
            Emit(p + "zero_c_equator_min_m", min);
            Emit(p + "zero_c_equator_max_m", max);
            Emit(p + "zero_c_equator_mean_m", n > 0 ? sum / n : double.NaN);
        }

        private static List<float> ToFloats(List<double> values)
        {
            var list = new List<float>(values.Count);
            foreach (double v in values) list.Add((float)v);
            return list;
        }
    }
}
