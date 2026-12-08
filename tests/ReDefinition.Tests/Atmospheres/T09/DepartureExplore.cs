using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using AtmoSim.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Tests.Atmospheres.C25;

namespace ReDefinition.Tests.Atmospheres.T09
{
    // FERN-STRUKTUR (12-02, the owner: "Gibt es ein fundamentales Problem, das verhindert, dass wir realistische Bilder hinbekommen?"): an offline try of the
    // departure points. The generator has no memory: a place's cloud is what the templates say now, not the air the wind brought. Its wind is a function of
    // the place and the time, so the air's origin some hours back can be found by integrating it backward; a pattern read at the origin carries the flow's
    // history (stretched, folded, wound). Three pictures of one region (u8, size x size, row 0 north): the generator's cover; the cover broken by a pattern
    // read at the place itself; the same with the pattern read at the departure point. The amount is the same in the last two (cloud where the pattern's rank
    // is below the cover), only the arrangement differs. Nothing of the game changes.
    [TestClass]
    public class DepartureExplore
    {
        public TestContext TestContext { get; set; }

        private static double Hash2(long x, long y, long s)
        {
            ulong h = (ulong)(x * 73856093L ^ y * 19349663L ^ s * 83492791L);
            h ^= h >> 33; h *= 0xff51afd7ed558ccdUL; h ^= h >> 33; h *= 0xc4ceb9fe1a85ec53UL; h ^= h >> 33;
            return (h >> 11) * (1.0 / 9007199254740992.0);
        }

        private static double Value(double x, double y, long s)
        {
            long x0 = (long)Math.Floor(x), y0 = (long)Math.Floor(y);
            double fx = x - x0, fy = y - y0;
            fx = fx * fx * (3 - 2 * fx); fy = fy * fy * (3 - 2 * fy);
            double a = Hash2(x0, y0, s), b = Hash2(x0 + 1, y0, s), c = Hash2(x0, y0 + 1, s), d = Hash2(x0 + 1, y0 + 1, s);
            return a + (b - a) * fx + (c - a) * fy + (a - b - c + d) * fx * fy;
        }

        // a pattern of 40, 20, 10 and 5 km on a plane of km (east, north) about the region's centre
        private static double Pattern(double eKm, double nKm)
        {
            double v = 0.0, amp = 0.5, sum = 0.0, scale = 40.0;
            for (int o = 0; o < 4; o++) { v += amp * Value(eKm / scale, nKm / scale, 17 + o); sum += amp; amp *= 0.6; scale *= 0.5; }
            return v / sum;
        }

        [TestMethod, TestCategory("Explore")]
        public void ThePatternAtTheAirsOrigin()
        {
            BodyClimate climate;
            GeneratorField field = SkyMapsExplore.KerbinField(664216370, out climate);
            BodyParams p = field.StateOf(FieldFixture.BodyIndex).Parameters.Clone();
            p.SunLonOffsetRad = -90.1 * Math.PI / 180.0;
            var g = new WeatherGenerator(p, field.StateOf(FieldFixture.BodyIndex).Seed);
            double a = p.RadiusM;
            double lat0 = -45.9 * Math.PI / 180.0, lon0 = 145.6 * Math.PI / 180.0, ut = 2145403.0;
            string hText = Environment.GetEnvironmentVariable("DEPART_HOURS");
            double hours = string.IsNullOrEmpty(hText) ? 12.0 : double.Parse(hText, System.Globalization.CultureInfo.InvariantCulture);
            const int size = 512;
            const double halfKm = 300.0, dt = 1800.0;
            int steps = (int)Math.Round(hours * 3600.0 / dt);
            var cover = new byte[size * size];
            var here = new byte[size * size];
            var origin = new byte[size * size];
            var travel = new float[size * size];
            var carried = new byte[size * size];
            var both = new byte[size * size];
            long samples = 0;
            var watch = Stopwatch.StartNew();
            Parallel.For(0, size, j =>
            {
                long mySamples = 0;
                for (int i = 0; i < size; i++)
                {
                    double eKm = -halfKm + (i + 0.5) * 2.0 * halfKm / size, nKm = halfKm - (j + 0.5) * 2.0 * halfKm / size;
                    double lat = lat0 + nKm * 1000.0 / a, lon = lon0 + eKm * 1000.0 / (a * Math.Cos(lat));
                    Weather w;
                    g.Sample(lat, lon, 0.0, ut, out w, true);
                    mySamples++;
                    double c = w.Coverage;
                    // back along the wind: midpoint steps
                    double la = lat, lo = lon, t = ut;
                    for (int k = 0; k < steps; k++)
                    {
                        Weather w1, w2;
                        g.Sample(la, lo, 0.0, t, out w1, false);
                        double laM = la - 0.5 * dt * w1.WindNorth / a, loM = lo - 0.5 * dt * w1.WindEast / (a * Math.Max(Math.Cos(la), 0.05));
                        g.Sample(laM, loM, 0.0, t - 0.5 * dt, out w2, false);
                        la -= dt * w2.WindNorth / a;
                        lo -= dt * w2.WindEast / (a * Math.Max(Math.Cos(laM), 0.05));
                        t -= dt;
                        mySamples += 2;
                    }
                    double eO = (lo - lon0) * a * Math.Cos(la) / 1000.0, nO = (la - lat0) * a / 1000.0;
                    // the cover the air had at its origin then: the cloud carried with the air (a Lagrangian memory of the cover), half and half with today's
                    Weather wO;
                    g.Sample(la, lo, 0.0, t, out wO, true);
                    mySamples++;
                    double carriedC = 0.5 * c + 0.5 * wO.Coverage;
                    carried[j * size + i] = (byte)Math.Round(255.0 * Math.Max(0.0, Math.Min(1.0, carriedC)));
                    double rankO = Pattern(eO, nO);
                    both[j * size + i] = (byte)Math.Round(255.0 * Math.Max(0.0, Math.Min(1.0, (carriedC - rankO) / 0.08 + 0.5)));
                    double rankHere = Pattern(eKm, nKm), rankOrigin = Pattern(eO, nO);
                    int k2 = j * size + i;
                    cover[k2] = (byte)Math.Round(255.0 * Math.Max(0.0, Math.Min(1.0, c)));
                    // a soft edge of 0.08 of the rank (the field's outline is soft as well)
                    here[k2] = (byte)Math.Round(255.0 * Math.Max(0.0, Math.Min(1.0, (c - rankHere) / 0.08 + 0.5)));
                    origin[k2] = (byte)Math.Round(255.0 * Math.Max(0.0, Math.Min(1.0, (c - rankOrigin) / 0.08 + 0.5)));
                    travel[k2] = (float)Math.Sqrt((eO - eKm) * (eO - eKm) + (nO - nKm) * (nO - nKm));
                }
                System.Threading.Interlocked.Add(ref samples, mySamples);
            });
            double seconds = watch.Elapsed.TotalSeconds;
            string folder = Environment.GetEnvironmentVariable("DEPART_OUT") ?? Path.Combine(Path.GetTempPath(), "departure");
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, "cover.u8"), cover);
            File.WriteAllBytes(Path.Combine(folder, "here.u8"), here);
            File.WriteAllBytes(Path.Combine(folder, "origin.u8"), origin);
            File.WriteAllBytes(Path.Combine(folder, "carried.u8"), carried);
            File.WriteAllBytes(Path.Combine(folder, "both.u8"), both);
            float most = 0f; double mean = 0.0;
            foreach (float v in travel) { most = Math.Max(most, v); mean += v; }
            TestContext.WriteLine("region " + (2 * halfKm) + " km square at " + size + " px, " + hours + " h back in " + steps + " steps: " + samples + " samples in "
                + seconds.ToString("F1") + " s (" + (seconds * 1e6 * Environment.ProcessorCount / samples).ToString("F1") + " us a sample a thread); travel mean "
                + (mean / travel.Length).ToString("F0") + " km, most " + most.ToString("F0") + " km; written to " + folder);
        }
    }
}
