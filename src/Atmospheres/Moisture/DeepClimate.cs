using System;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using D = ReDefinition.Atmospheres.Regime.RegimeDiagnosis;
using Data = ReDefinition.Atmospheres.Moisture.DeepResponseData;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Atmospheres.Moisture
{
    // One immutable setup per body. The weather sample is independent of the
    // requested time and camera. Only the convection diagnosis uses this contrast.
    internal sealed class DeepClimate
    {
        private const int N = ClimateTable.Bands;
        private const int Times = 64, Sites = 1024;
        // Spherical band means of the ground-relative 5 km excess, J/kg,
        // from the same NCEP R1 MAM+SON 2013-2022 fields as the spread.
        private static readonly double[] ReferenceExcess =
            { 4526.7, 237.5, -4779.1, -6834.7, -11068.5, -13584.2, -18295.0, -26593.6, -31010.5 };

        internal readonly double[] Offset = new double[N];
        internal readonly double[] Ocean = new double[N];
        internal readonly double[] Land = new double[N];

        private struct Column
        {
            internal ClimateTable.BandW Basis;
            internal int Band;
            internal double Water, Actual, Sigma, Calm, Humidity;
        }

        private static Column[] Sample(SkeletonBody body)
        {
            var c = body.RequiredWeather;
            var climate = body.Climate;
            var columns = new Column[Times * Sites];
            var dates = new Random(178);
            var locations = new Random(2178);
            double step = body.Lattice.KeyframeSeconds;
            double first = Math.Floor(1e7 / step) * step;
            double day = DynamicsReferences.SiderealDayS(body.Sheet.Reference) / body.St;
            for (int j = 0; j < Times; j++)
            {
                double ut = first + Math.Floor(dates.NextDouble() * 240 * day / step) * step;
                var sk = new Skel(body);
                var cells = new WeatherCellList(sk);
                var snap = sk.At(ut);
                for (int i = 0; i < Sites; i++)
                {
                    double lat = Math.Asin(2 * ((i + locations.NextDouble()) / Sites) - 1);
                    double lon = Math.PI * (2 * locations.NextDouble() - 1);
                    double water = Clamp(body.WaterAt(lat, lon));
                    double h = Math.Max(0, body.HEffAt(lat, lon) * body.Sv);
                    // Use the raw spread and inputs here. The completed response
                    // must never be requested recursively during setup.
                    cells.TriggerInputs(snap, lat, lon, out var current, out _);
                    var spread = climate.Spread(lat, water);
                    double low = SkeletonMoisture.Low(c, climate, lat, h, water, 0);
                    double mid = SkeletonMoisture.Mid(c, climate, lat, h, water, 0, 0);
                    double high = SkeletonMoisture.High(c, climate, lat, h, water, 0, 0);
                    D.Convective(c, lat, h, D.ColumnT(c, lat, h, 0, 0), low, 0, 0, out _, out _, out var calm);
                    double r = D.ColumnRh(c, lat, 0, 0, h, h + RdfReference.LevelRefM(0),
                        Math.Max(RdfReference.LevelRefM(1), h + RdfReference.LevelGroundClearE),
                        Math.Max(RdfReference.LevelRefM(2), h + RdfReference.LevelGroundClearE), low, mid, high);
                    columns[j * Sites + i] = new Column
                    {
                        Band = Math.Min(N - 1, (int)(ClimateTable.ReferenceLatitudeRad(lat) * 18 / Math.PI)),
                        Basis = ClimateTable.BandWeights(lat), Water = water,
                        Actual = current.ExcessJ + spread.Oh, Sigma = spread.Sh,
                        Calm = calm.ExcessJ + spread.Oh, Humidity = r + spread.Or
                    };
                }
            }
            return columns;
        }

        // Match band averages of the actual interpolant. The removed global
        // difference keeps the body's own mean energy, even for an all-ocean body.
        private void SolveContrast(Column[] columns)
        {
            var a = new double[N, N];
            var count = new int[N];
            foreach (var x in columns)
            {
                int i = x.Band;
                var b = x.Basis;
                count[i]++;
                Offset[i] += x.Actual;
                a[i, b.I0] += b.W0;
                a[i, b.I1] += b.W1;
                a[i, b.I2] += b.W2;
                a[i, b.I3] += b.W3;
            }
            double anchor = 0;
            for (int i = 0; i < N; i++)
            {
                if (count[i] == 0) throw new InvalidOperationException("No reference latitude samples");
                Offset[i] = ReferenceExcess[i] - Offset[i] / count[i];
                anchor += Offset[i] * (Math.Sin((i + 1) * Math.PI / (2 * N)) - Math.Sin(i * Math.PI / (2 * N)));
            }
            // The matrix is strictly diagonally dominant for these stratified rows.
            for (int i = 0; i < N; i++)
            {
                Offset[i] = (Offset[i] - anchor) * count[i];
                double other = 0;
                for (int j = 0; j < N; j++) if (i != j) other += Math.Abs(a[i, j]);
                if (!(a[i, i] > other)) throw new InvalidOperationException("Unresolved climate basis");
            }
            for (int i = 0; i < N; i++)
            {
                double pivot = a[i, i];
                Offset[i] /= pivot;
                for (int k = i + 1; k < N; k++) a[i, k] /= pivot;
                for (int j = 0; j < N; j++)
                {
                    if (i == j) continue;
                    Offset[j] -= a[j, i] * Offset[i];
                    for (int k = i + 1; k < N; k++) a[j, k] -= a[j, i] * a[i, k];
                }
            }
        }

        private static double Clamp(double x) => Math.Max(0, Math.Min(1, x));

        private static double Read(int row, int i, int j)
        {
            if (i < 0 || j < 0 || i >= Data.EnergySteps || j >= Data.HumiditySteps) return 0;
            int key = (row * Data.EnergySteps + i) * Data.HumiditySteps + j;
            int index = Array.BinarySearch(Data.Indices, checked((ushort)key));
            return index < 0 ? 0 : Data.Response[index];
        }

        // Bilinear climate translations. Missing support falls continuously
        // to zero across the last bin. Extrapolation beyond it stays zero.
        internal static double Demand(int row, double h, double r)
        {
            double x = (h - Data.Climate[2 * row]) / 2500 + Data.EnergySteps / 2;
            double y = (r - Data.Climate[2 * row + 1]) / .05 + Data.HumiditySteps / 2;
            if (x <= -1 || x >= Data.EnergySteps || y <= -1 || y >= Data.HumiditySteps) return 0;
            int i = (int)Math.Floor(x), j = (int)Math.Floor(y);
            double f = x - i, g = y - j;
            return (1 - f) * ((1 - g) * Read(row, i, j) + g * Read(row, i, j + 1))
                 + f * ((1 - g) * Read(row, i + 1, j) + g * Read(row, i + 1, j + 1));
        }

        internal static double Interpolate(double[] values, ClimateTable.BandW b)
        {
            return b.W0 * values[b.I0] + b.W1 * values[b.I1] + b.W2 * values[b.I2] + b.W3 * values[b.I3];
        }

        internal DeepClimate(SkeletonBody body)
        {
            var columns = Sample(body);
            SolveContrast(columns);
            var mass = new double[2 * N];
            var energy = new double[2 * N];
            var moisture = new double[2 * N];
            var capacity = new double[2 * N];
            foreach (var x in columns)
            {
                double offset = Interpolate(Offset, x.Basis);
                double excess = x.Actual + offset;
                double p = x.Sigma > 0 ? D.NormCdf(excess / x.Sigma) : excess > 0 ? 1 : 0;
                for (int c = 0; c < 2; c++)
                {
                    int i = x.Band + N * c;
                    double w = c == 0 ? x.Water : 1 - x.Water;
                    mass[i] += w;
                    energy[i] += w * (x.Calm + offset);
                    moisture[i] += w * x.Humidity;
                    capacity[i] += w * p;
                }
            }
            for (int i = 0; i < mass.Length; i++)
            {
                if (capacity[i] <= 0) continue;
                double demand = Demand(i, energy[i] / mass[i], moisture[i] / mass[i]);
                (i < N ? Ocean : Land)[i % N] = Clamp(demand * mass[i] / capacity[i]);
            }
        }

        internal double Conditional(ClimateTable.BandW b, double water)
        {
            return water * Clamp(Interpolate(Ocean, b)) + (1 - water) * Clamp(Interpolate(Land, b));
        }
    }
}
