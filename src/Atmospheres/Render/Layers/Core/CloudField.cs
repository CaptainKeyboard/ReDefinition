using System;

namespace ReDefinition.Atmospheres
{
    // CLOUD FIELD (owner 2026-11-19): the arrangement and the body of the cumuliform cloud types from the weather map and ONE multi-scale field, without a lattice. The shaders read the
    // field through FieldCloud (CloudCells.cginc); Cloud below is that function's twin on the CPU.
    //
    // The field u(x) is horizontal and tileable (TileM), a Gaussian field with the power spectrum |k|^-Slope between the wavelengths LambdaMaxM and LambdaMinM (spectral synthesis: amplitude
    // |k|^(-Slope/2), the phase a hash of the wavenumber, the real part of the inverse FFT), its value replaced by its rank, so the share of the points with u < f is f for every f. A cloud exists
    // where u(x) is below the map's local cloud share f: the mean cover stays the map's, and the sets {u < f} have the power-law sizes, fractal edges, clusters and gaps of the field's spectrum.
    // The texture's channels: r u, g the gradient of u in rank per km (the distance to the edge of {u < f} in m is (f - u) / (g / 1000), the dome's horizontal depth), b the field smoothed over
    // CoarseSigmaM and ranked again (low in the cores of the clusters: the clouds there are taller).
    //
    // Numbers and their sources (each checked against the paper's text, 2026-11-19):
    //  - Slope 8/3: the 2D power spectrum of a field whose 1D spectrum is k^-5/3, the scaling of cloud fields from tens of m to hundreds of km (Cahalan and Snider 1989; Davis et al. 1994, 1996 for
    //    the liquid water path and radiance spectra). The excursion sets of such a field are the clouds of a scale-free size distribution.
    //  - The size distribution of the sets the measurement is made against: n(l) ~ l^-1.66 (Wood and Field 2011, chord and sqrt-area size, 0.1 < l < 1000 km, all cloud types) and ~ l^-1.7 for cumulus
    //    up to a scale break (Neggers, Jonker and Siebesma 2003), equivalent to a density of the area n(A) ~ A^-1.33 to A^-1.35.
    //  - The perimeter-area dimension of the clouds' outlines: 1.2 to 1.35 for clouds under about 1 km^2, 1.5 to 1.55 above (Lovejoy 1982; Cahalan and Joseph 1989; Benner and Curry 1998).
    //  - Cloud streets: the horizontal convective rolls' spacing is 2 to 3 times the depth of the boundary layer, their length several times the spacing (Etling and Brown 1993): the class's Stretch lengthens the lookup along the wind.
    //  The aspect, the top gain and the scale factor of each class are tuned against the owner's accepted single-cloud look (pictures), not measured values.
    internal static class CloudField
    {
        internal const int Size = 1024;
        internal const double TileM = 102400.0;
        // A HEAP IS ITS CLOUDS (WOLKEN-KONZEPT F2; the shader's FIELD_TURRET, FIELD_HEAP_SADDLE, FIELD_HEAP_MERGE): the share at which the field's clouds
        // touch (the percolation threshold of a two-dimensional random field), the heap's saddle height over the body's height at most, and the rank
        // over which it rises.
        internal const double Turret = 0.5, HeapSaddle = 0.5, HeapMerge = 0.2;
        internal const double LambdaMinM = 400.0, LambdaMaxM = 20000.0, CoarseSigmaM = 3000.0;
        internal const double Slope = 8.0 / 3.0;
        internal const uint Seed = 0x51ED;
        // The classes of a type's cloud form by name (cfg key form); 0: none.
        private static readonly string[] Names = { "none", "humilis", "mediocris", "congestus", "altocumulus", "stratocumulus", "calvus", "incus",
            "stratus", "nimbostratus", "fog", "cirrus", "cirrostratus", "anvil", "altostratus" };

        internal static int ClassOf(string name)
        {
            if (name == null) return 0;
            for (int i = 0; i < Names.Length; i++) if (string.Equals(Names[i], name.Trim(), StringComparison.OrdinalIgnoreCase)) return i;
            return 0;
        }

        // The class table (x aspect: the dome's horizontal semi-axis over its height, y the top gain by the coarse channel, z the scale factor of the lookup (features 1 / z of the field's size),
        // w the street stretch along the wind, and the fifth number: 1 a SHEET, 0 CELLS (WOLKEN-KONZEPT F5). Cells: a body of bulges (CellBody) in place of the type's lift, erosion and noise, a
        // top that follows the map's surplus, the heap's domes (the cumulus family, as built). A sheet: the field places it (its patches and gaps carry the map's share) and has no body: the
        // field's distance from the outline raises the map value of the type's own map path from the threshold at the outline to the full map over aspect x the type's height inside (no domes:
        // a merged sheet is flat; its lift, profile, pannus, erosion and noise shape it, and its rim is torn by its own noise): stratus fractus, fog banks, a frontal shield's rim, cirrus patches,
        // the anvil around its towers (WMO atlas).
        // The sixth number (WOLKEN-KONZEPT N3): the height band whose flow orients the stretch (0 the low band, 1 the high band; CloudFlow). A stretch above 1 is the stretch where the
        // band's flow is strong (streets in a fresh wind, frontal bands where the flow deforms, cirrus streaks under the jet); where it is calm the class is round (CloudFlow.Strength).
        // The stretches of N3 (TUNING toward the reference pictures; streets 2 to 3 times as long as their spacing and more, Etling and Brown 1993): humilis 3, mediocris 2,
        // nimbostratus 3, cirrus 4, cirrostratus 2; altocumulus 2 and stratocumulus 3 as before. Congestus, calvus and the incus tower stay round, the anvil keeps the tower's
        // stretch and scale (its places are the towers').
        internal static readonly float[][] Classes =
        {
            new float[] { 1f, 0f, 1f, 1f, 0f, 0f },          // none
            new float[] { 1.0f, 0.30f, 1.5f, 3f, 0f, 0f },   // humilis: as wide as tall, the smallest clouds; in streets in a fresh wind
            new float[] { 1.0f, 0.35f, 1.0f, 2f, 0f, 0f },   // mediocris
            new float[] { 0.8f, 0.40f, 0.7f, 1f, 0f, 0f },   // congestus: taller than wide, towers
            new float[] { 2.5f, 0.20f, 2.0f, 2f, 0f, 0f },   // altocumulus: small flat elements
            new float[] { 4.0f, 0.15f, 0.8f, 3f, 0f, 0f },   // stratocumulus: flat, merged tessellations, rounded masses and rolls (WMO definition)
            new float[] { 0.8f, 0.30f, 0.7f, 1f, 0f, 0f },   // calvus: round heads
            new float[] { 0.7f, 0.30f, 0.5f, 1f, 0f, 0f },   // incus tower
            // the sheets' rims (aspect x the type's height) are where a sheet frays, a few hundred m: a ramp wider than the field's small features blurs its ragged edge away
            // and leaves the smooth level line of the large scales and the weather map's polygons (texels of 7.4 km; PRUEFPROTOKOLL 436), a much wider one is a half-thin veil
            new float[] { 0.4f, 0f, 1.0f, 1f, 1f, 0f },      // stratus: a deck of 0.84 km frays over about 0.34 km; at a partial cover its fragments (fractus)
            new float[] { 0.25f, 0f, 0.5f, 3f, 1f, 0f },     // nimbostratus: a 2 km shield frays over about 0.5 km, features of 0.8 to 40 km; in bands along a front
            new float[] { 1.5f, 0f, 1.0f, 1f, 1f, 0f },      // fog: banks of about 0.2 km depth with a rim of about 0.3 km
            new float[] { 0.3f, 0f, 1.5f, 4f, 1f, 1f },      // cirrus: patches of 0.27 to 13 km fraying over 0.5 km, streaks along the upper wind
            new float[] { 0.4f, 0f, 0.5f, 2f, 1f, 1f },      // cirrostratus: a veil of 1.2 km frays over about 0.5 km
            new float[] { 0.06f, 0f, 0.5f, 1f, 1f, 1f },     // anvil: the incus tower's scale and stretch, so its places are the towers' (it spreads around them); its type spans the
                                                             // whole 9.3 km layer, so 0.06 is a rim of about 0.56 km
            new float[] { 1.0f, 0f, 0.5f, 2f, 1f, 0f }       // altostratus (item 1b): a grey-white sheet of the middle level, smooth (no domes), large features, fraying over about its
                                                             // height at a rim; slightly stretched along a front's flow
        };

        // The band of a form (the sixth number; 0 where a form has none).
        internal static int BandOf(float[] form)
        {
            return form != null && form.Length > 5 && form[5] > 0.5f ? 1 : 0;
        }

        // Whether a form's numbers (Form, Classes) are a sheet's (the fifth number; WOLKEN-KONZEPT F5).
        internal static bool IsSheet(float[] form)
        {
            return form != null && form.Length > 4 && form[4] > 0.5f;
        }

        // THE FORM NUMBERS ARE KEYS OF THE TYPE (master plan 47.U stage 2): a type names a class (cfg key form) and may set each of the four numbers itself (cfg keys formAspect,
        // formTopGain, formScale, formStretch). Every distinct set of four is a FORM SLOT (the shaders' _FieldC; slot 0: no form, slots 1 to 7 the classes as named); the type
        // tables carry the slot. Between two neighbouring types the form is the nearer type's, as the class was (a blend of the aspect and the top gain across
        // the transition changes the seven accepted types' looks there: it waits for the owner's pair, PRUEFPROTOKOLL 406).
        // 24 (the shaders' FIELD_FORM_SLOTS): the 14 classes and room for the types' own numbers (16 until WOLKEN-KONZEPT F5 added the six sheet classes).
        internal const int FormSlots = 24;
        // The slots: the classes first; a slot is written once, before the count that publishes it rises, so the readers (a per-sample path on worker threads) take no lock.
        private static readonly float[][] forms = InitialForms();
        private static volatile int formCount = Classes.Length;
        // A type's own numbers found no free slot (more than FormSlots - 1 distinct forms in the session): CloudFieldGpu says so once in the log.
        internal static bool FormsFull { get; private set; }

        private static float[][] InitialForms()
        {
            var all = new float[FormSlots][];
            for (int i = 0; i < Classes.Length; i++) all[i] = (float[])Classes[i].Clone();
            return all;
        }

        // The four numbers of a slot (x aspect, y top gain, z scale, w stretch), not to be written to; slot 0 and an unknown slot: no form's.
        internal static float[] Form(int slot)
        {
            return slot > 0 && slot < formCount ? forms[slot] : forms[0];
        }

        // The slot of a type's form: the named class with the numbers the type sets itself (the aspect, the scale and the stretch above 0, the top gain from 0; else the
        // class's own). 0: no form (no class and no number of its own).
        internal static int SlotOf(string name, float aspect, float topGain, float scale, float stretch)
        {
            int cls = ClassOf(name);
            bool ownAspect = aspect > 0f, ownTop = topGain >= 0f, ownScale = scale > 0f, ownStretch = stretch > 0f;
            if (!ownAspect && !ownTop && !ownScale && !ownStretch) return cls;
            float[] c = Classes[cls];
            // the sheet or cells of the class (none: cells)
            float[] own = { ownAspect ? aspect : c[0], ownTop ? topGain : c[1], ownScale ? scale : c[2], ownStretch ? stretch : c[3], c[4], c[5] };
            lock (forms)
            {
                int count = formCount;
                for (int i = 1; i < count; i++)
                    if (forms[i][0] == own[0] && forms[i][1] == own[1] && forms[i][2] == own[2] && forms[i][3] == own[3] && forms[i][4] == own[4] && forms[i][5] == own[5]) return i;
                if (count >= FormSlots)
                {
                    // The table is full: the type draws its class's own numbers (no class: no form).
                    FormsFull = true;
                    return cls;
                }
                forms[count] = own;
                formCount = count + 1;
                return count;
            }
        }

        // The hash of CloudCells (the same constants), for the phase of a wavenumber.
        private static uint PhaseHash(int kx, int ky, uint seed)
        {
            unchecked { return CloudCells.Hash((uint)kx * 0x9E3779B1u ^ (uint)ky * 0x85EBCA6Bu ^ seed * 0xC2B2AE35u); }
        }

        // The Gaussian field (not ranked) of the spectrum between the wavelengths, size x size, row j (y), column i (x); sigmaM > 0 smooths it with a Gaussian of that width.
        internal static double[] Gaussian(int size, double tileM, double slope, double lambdaMinM, double lambdaMaxM, uint seed, double sigmaM)
        {
            double[] re = new double[size * size], im = new double[size * size];
            double kmin = tileM / lambdaMaxM, kmax = tileM / lambdaMinM;
            for (int j = 0; j < size; j++)
            {
                int ky = j < size / 2 ? j : j - size;
                for (int i = 0; i < size; i++)
                {
                    int kx = i < size / 2 ? i : i - size;
                    double kk = Math.Sqrt((double)kx * kx + (double)ky * ky);
                    if (kk < kmin || kk > kmax) continue;
                    double amp = Math.Pow(kk, -0.5 * slope);
                    if (sigmaM > 0.0)
                    {
                        double w = 2.0 * Math.PI * sigmaM / tileM * kk;
                        amp *= Math.Exp(-0.5 * w * w);
                    }
                    double phase = 2.0 * Math.PI * CloudCells.Unit(PhaseHash(kx, ky, seed));
                    re[j * size + i] = amp * Math.Cos(phase);
                    im[j * size + i] = amp * Math.Sin(phase);
                }
            }
            Fft2(re, im, size, true);
            return re;
        }

        // The ranks of the values, 0..1 (the uniform field).
        internal static float[] Rank(double[] v)
        {
            int n = v.Length;
            int[] order = new int[n];
            double[] keys = (double[])v.Clone();
            for (int i = 0; i < n; i++) order[i] = i;
            Array.Sort(keys, order);
            float[] rank = new float[n];
            for (int r = 0; r < n; r++) rank[order[r]] = (float)((r + 0.5) / n);
            return rank;
        }

        // (Until WOLKEN-KONZEPT F4, 2026-11-29, one ranked field Build: r u, g the rank's gradient per km, b the coarse rank; now the living field, BuildLife below.)
        // The rank field of one living field's G (channel 0 as Phi(G), the rest 0): the far mean's spread is taken from it (MipSpread), as from the ranked field before.
        internal static float[] RankOf(float[] life, int size)
        {
            var o = new float[size * size * 4];
            for (int k = 0; k < size * size; k++) o[k * 4] = (float)Phi(life[k * 4]);
            return o;
        }

        // ---- THE CLOUDS' LIFE (WOLKEN-KONZEPT F4, 2026-11-29) ----
        // Two independent Gaussian fields G1, G2 of the same spectrum (two phase seeds); the field at the time t is G = cos(w t) G1 + sin(w t) G2: at every t a Gaussian
        // field of the SAME spectrum and unit variance, so the share {u < f} with u = Phi(G) stays f exactly (the weather's amount) while every cloud, an excursion set,
        // grows, merges, splits and dissolves continuously (no pop). The correlation of the field over a time d is cos(w d): it falls to a half in a sixth of the period.
        // LifePeriodS: 90 minutes, a half-correlation of 15 minutes: the lifetimes of shallow cumulus in large-eddy simulations with tracking run from minutes to about
        // two hours, most of them short (Dawe and Austin 2012, ACP 12, 1101, the lifetime histogram's axis 0 to 60 minutes; Heus and Seifert 2013, GMD 6, 1261, its
        // axis 0 to 120 minutes); the papers' mean was not read (their text extraction failed; the figures' ranges only): the number is set from those ranges.
        // Each field's channels: x G (unit variance), y and z its gradient per km (smoothed over 7 pixels, as the rank's gradient was), w the coarse field (smoothed
        // over CoarseSigmaM, unit variance). Every channel combines linearly: the shaders and Cloud below combine the two at the phase (c, s).
        internal const double LifePeriodS = 5400.0;
        internal const uint Seed2 = 0x7A3C;
        // The mean size of a gradient spread about its mean m: sqrt(|m|^2 + pi / 4 x its variance), exact for m = 0 (a two-dimensional Gaussian vector's mean size is
        // sqrt(pi / 4) of its root mean square: the Rayleigh distribution) and for a spread small against m: the box's mean SIZE the rank's gradient was before.
        internal const double MeanSizeShare = Math.PI / 4.0;

        internal static float[] BuildLife(uint seed, int size = Size)
        {
            double[] g = Gaussian(size, TileM, Slope, LambdaMinM, LambdaMaxM, seed, 0.0);
            double[] c = Gaussian(size, TileM, Slope, LambdaMinM, LambdaMaxM, seed, CoarseSigmaM);
            Normalise(g);
            Normalise(c);
            double px = TileM / size;
            var gx = new double[size * size];
            var gy = new double[size * size];
            for (int j = 0; j < size; j++)
                for (int i = 0; i < size; i++)
                {
                    gx[j * size + i] = (g[j * size + (i + 1) % size] - g[j * size + (i + size - 1) % size]) / (2.0 * px) * 1000.0;
                    gy[j * size + i] = (g[((j + 1) % size) * size + i] - g[((j + size - 1) % size) * size + i]) / (2.0 * px) * 1000.0;
                }
            double[] sx = Box(gx, size, 3), sy = Box(gy, size, 3);
            lastBoxLoss = VarianceOf(gx) + VarianceOf(gy) - VarianceOf(sx) - VarianceOf(sy);
            lastBoxLossG = 1.0 - VarianceOf(Box(g, size, 3));
            float[] o = new float[size * size * 4];
            for (int k = 0; k < size * size; k++)
            {
                o[k * 4] = (float)g[k];
                o[k * 4 + 1] = (float)sx[k];
                o[k * 4 + 2] = (float)sy[k];
                o[k * 4 + 3] = (float)c[k];
            }
            return o;
        }

        // The phase of the clouds' life at the life clock t (s): (cos, sin) of 2 pi t / LifePeriodS.
        internal static void LifePhase(double t, out double c, out double s)
        {
            double a = 2.0 * Math.PI * t / LifePeriodS;
            c = Math.Cos(a);
            s = Math.Sin(a);
        }

        // The standard normal distribution and density (Abramowitz and Stegun 26.2.17 for the distribution, |error| < 7.5e-8; the shader's FieldPhi takes the same).
        internal static double Phi(double x)
        {
            double z = Math.Abs(x), t = 1.0 / (1.0 + 0.2316419 * z);
            double p = t * (0.319381530 + t * (-0.356563782 + t * (1.781477937 + t * (-1.821255978 + t * 1.330274429))));
            double q = 1.0 - Density(z) * p;
            return x >= 0.0 ? q : 1.0 - q;
        }

        internal static double Density(double x)
        {
            return 0.3989422804014327 * Math.Exp(-0.5 * x * x);
        }

        // The gradient's variance the 7-pixel box took away (both components) in the last BuildLife: the box keeps the vector's mean, the size of the gradient
        // inside the box comes back as sqrt(|mean|^2 + this) (Living.BoxLoss).
        [ThreadStatic] private static double lastBoxLoss;
        // And G's own variance inside the box (1 less the boxed field's variance): the box's mean of the density phi(G) is phi(G / sqrt(1 + this)) / sqrt(1 + this)
        // (a Gaussian spread about the point's G), as the rank's gradient before was the box's mean of phi(G) |grad G| (Living.BoxLossG).
        [ThreadStatic] private static double lastBoxLossG;

        private static double VarianceOf(double[] v)
        {
            return Variance(v, v.Length);
        }

        private static void Normalise(double[] v)
        {
            double sum = 0.0, squares = 0.0;
            for (int k = 0; k < v.Length; k++) { sum += v[k]; squares += v[k] * v[k]; }
            double mean = sum / v.Length, sd = Math.Sqrt(Math.Max(squares / v.Length - mean * mean, 1e-300));
            for (int k = 0; k < v.Length; k++) v[k] = (v[k] - mean) / sd;
        }

        private static double[] Box(double[] v, int size, int r)
        {
            var o = new double[size * size];
            for (int j = 0; j < size; j++)
                for (int i = 0; i < size; i++)
                {
                    double s = 0;
                    for (int dj = -r; dj <= r; dj++)
                        for (int di = -r; di <= r; di++) s += v[((j + dj + size) % size) * size + (i + di + size) % size];
                    o[j * size + i] = s / ((2 * r + 1) * (2 * r + 1));
                }
            return o;
        }

        // The living field: its two fields (BuildLife of Seed and Seed2), their size and the phase (cos, sin) of its life clock (At).
        internal struct Living
        {
            public float[] F1, F2;
            public int N;
            public double C, S;
            // The gradient's variance inside the 7-pixel box (per km squared, both components): the size of the gradient at a point is sqrt(|the box's mean|^2 + this), the
            // root mean square over the box. It keeps the size where the box's mean vector cancels (at an extreme or a saddle of G, where the distance to a cloud's edge,
            // (f - u) over the gradient, would run away), as the rank's gradient before was the box's mean SIZE, never 0.
            public double BoxLoss;
            // G's variance inside the box (lastBoxLossG): the density phi is the box's mean over it.
            public double BoxLossG;

            internal static Living Build(int size = Size)
            {
                float[] f1 = BuildLife(Seed, size);
                double loss = lastBoxLoss, lossG = lastBoxLossG;
                return new Living { F1 = f1, F2 = BuildLife(Seed2, size), N = size, C = 1.0, S = 0.0, BoxLoss = loss, BoxLossG = lossG };
            }

            // The same field at the life clock t (s; CloudFieldDrift.LifeSeconds).
            internal Living At(double t)
            {
                Living l = this;
                LifePhase(t, out l.C, out l.S);
                return l;
            }
        }

        // Item 3.1 (the I1 port): the field's rms gradient at its finest level in 1/m at the native scale (the first field's gradient channels, per km):
        // the height law's k_c = it x the class's scale x aspect x the type's height / 2 (the shader's _FieldHL.x, CloudFieldGpu). Cached per field.
        private static float[] gradOf;
        private static double gradRms;
        internal static double GradRmsPerM(Living field)
        {
            // keyed on the first field's array: Living.At hands out a new object per phase over the same arrays
            if (ReferenceEquals(field.F1, gradOf)) return gradRms;
            double sum = 0.0;
            int n = field.N * field.N;
            for (int i = 0; i < n; i++)
            {
                double gx = field.F1[4 * i + 1], gy = field.F1[4 * i + 2];
                sum += gx * gx + gy * gy;
            }
            gradRms = Math.Sqrt(sum / n) / 1000.0;
            gradOf = field.F1;
            return gradRms;
        }

        // Item 2 (the I1 port): the field's correlation length at the native scale in m (the lag at which G's autocorrelation along x falls to 1/e, in texels of
        // TileM / Size): the far composite's renewal length is twice it over the class's scale (FarComposite.RenewalPerCorrelation; the shader's _FieldHL.w).
        internal static double CorrelationLengthM(Living field)
        {
            int n = field.N;
            double c0 = 0.0;
            for (int i = 0; i < n * n; i++) c0 += field.F1[4 * i] * field.F1[4 * i];
            for (int lag = 1; lag < n / 2; lag++)
            {
                double c = 0.0;
                // every 4th row is enough for the mean
                for (int y = 0; y < n; y += 4)
                    for (int x = 0; x < n; x++) c += field.F1[4 * (y * n + x)] * field.F1[4 * (y * n + (x + lag) % n)];
                c *= 4.0;
                if (c < Math.Exp(-1.0) * c0) return lag * TileM / n;
            }
            return 0.5 * TileM;
        }

        // The rank field u, its gradient's size in rank per km and the coarse rank at a point of the living field (the two fields' channels at the phase c, s).
        internal static void LifeAt(Living field, double xM, double yM, double scale, out double u, out double grad, out double coarse)
        {
            double g, gx, gy, cc;
            LifeChannels(field, xM, yM, scale, out g, out gx, out gy, out cc);
            Ranks(field, g, gx * gx + gy * gy, cc, out u, out grad, out coarse);
        }

        // The living field's raw channels at a point: G, its gradient (per km) and the coarse G at the phase c, s (the shader's _CloudFieldNow texel).
        internal static void LifeChannels(Living field, double xM, double yM, double scale, out double g, out double gx, out double gy, out double cc)
        {
            float[] f1 = field.F1, f2 = field.F2;
            int size = field.N;
            double c = field.C, s = field.S;
            g = c * Sample(f1, size, 0, xM, yM, scale) + s * Sample(f2, size, 0, xM, yM, scale);
            gx = c * Sample(f1, size, 1, xM, yM, scale) + s * Sample(f2, size, 1, xM, yM, scale);
            gy = c * Sample(f1, size, 2, xM, yM, scale) + s * Sample(f2, size, 2, xM, yM, scale);
            cc = c * Sample(f1, size, 3, xM, yM, scale) + s * Sample(f2, size, 3, xM, yM, scale);
        }

        // The rank, its gradient's size and the coarse rank from G, the square of its gradient's size and the coarse G.
        internal static void Ranks(Living field, double g, double gradSq, double cc, out double u, out double grad, out double coarse)
        {
            u = Phi(g);
            double inv = 1.0 / Math.Sqrt(1.0 + field.BoxLossG);
            grad = Density(g * inv) * inv * Math.Sqrt(gradSq + MeanSizeShare * field.BoxLoss);
            coarse = Phi(cc);
        }

        // ---- the field's spread inside a footprint (master plan 46.4, the far view's middle stage) ----

        // The mip levels the spread is given for (a 1024 texture has 11; the shader's array holds 12).
        internal const int SpreadLevels = 12;

        // For each mip level L of a channel: the half width a of the channel's values inside one texel of that level, taken as spread evenly over mean +- a.
        // The variance inside a box of level L is the whole field's variance less the variance of the level's means (the law of total variance, exact for the 2 x 2
        // box filter the mip chain is made with), and an even spread of variance v has the half width sqrt(3 v). Level 0: 0 (a texel holds one value); the coarsest
        // levels of the rank-uniform field: about 0.5 (its variance 1 / 12). FieldCloud takes it for the share of a pixel's footprint that lies inside the single
        // clouds, {u < f}: saturate((f - mean) / (2 a) + 0.5), the field's own filtered picture between the clouds and the map's share.
        internal static float[] MipSpread(float[] field, int size, int channel, int levels = SpreadLevels)
        {
            var spread = new float[levels];
            int n = size;
            var level = new double[n * n];
            for (int k = 0; k < n * n; k++) level[k] = field[k * 4 + channel];
            double whole = Variance(level, n * n);
            for (int l = 0; l < levels; l++)
            {
                spread[l] = (float)Math.Sqrt(3.0 * Math.Max(whole - Variance(level, n * n), 0.0));
                if (n == 1) continue;   // the last level is one texel: every further level repeats it
                int half = n / 2;
                for (int j = 0; j < half; j++)
                    for (int i = 0; i < half; i++)
                        level[j * half + i] = 0.25 * (level[(2 * j) * n + 2 * i] + level[(2 * j) * n + 2 * i + 1] + level[(2 * j + 1) * n + 2 * i] + level[(2 * j + 1) * n + 2 * i + 1]);
                n = half;
            }
            return spread;
        }

        private static double Variance(double[] v, int count)
        {
            double sum = 0.0, squares = 0.0;
            for (int k = 0; k < count; k++)
            {
                sum += v[k];
                squares += v[k] * v[k];
            }
            double mean = sum / count;
            return Math.Max(squares / count - mean * mean, 0.0);
        }

        // ---- the CPU lookup (the shader's tex2Dlod with the bilinear filter and the repeat wrap) ----

        // The channel of the field at the metres (x east, y north) of the map frame, bilinear, tiling; scale lengthens (below 1) or shortens the features.
        internal static double Sample(float[] field, int size, int channel, double xM, double yM, double scale)
        {
            double gx = xM * scale / TileM * size - 0.5, gy = yM * scale / TileM * size - 0.5;
            double fx0 = Math.Floor(gx), fy0 = Math.Floor(gy);
            double fx = gx - fx0, fy = gy - fy0;
            int x0 = (int)(((long)fx0 % size + size) % size), y0 = (int)(((long)fy0 % size + size) % size);
            int x1 = (x0 + 1) % size, y1 = (y0 + 1) % size;
            double a = field[(y0 * size + x0) * 4 + channel], b = field[(y0 * size + x1) * 4 + channel];
            double c = field[(y1 * size + x0) * 4 + channel], d = field[(y1 * size + x1) * 4 + channel];
            return (a * (1 - fx) + b * fx) * (1 - fy) + (c * (1 - fx) + d * fx) * fy;
        }

        // ---- the field's cloud on the CPU (the shader's FieldCloud for a point: a footprint of 0) ----

        // What the field says at a point of a layer's map, as the shader's FieldCloud (CloudCells.cginc) says it for a footprint of 0, so that the CPU readers of the clouds' place (the cloud
        // shadow's field: the sun's dimming) stand where the picture draws them. Returns 1: the map has a share here (Body then says whether the point is within a body's reach);
        // 0: none (no cloud). The field carries every share (master plan 47.U stage 2): the closed layer is the field at a share of 1, the map's surplus above
        // it carried on (see FieldCloud). The far mean of the shader is not here: a CPU reader asks for a point, not for a pixel's footprint.
        // field: the channels of Build (size x size x 4); cls: the type's form (aspect, top gain, scale, stretch: Form); windCos, windSin: the street direction; cov: the layer map's
        // value after the clear-sky rule; coverage, edge, amount: the layer's; u, v: the layer map's coordinate (u with the layer's shift, any value; v 0 north to 1 south); rm: the radius
        // of the layer's middle in m; typeHeightM: the type's height in m.
        // THE TWO STEPS (master plan 47.U stage 3, as the shaders' FieldCloud and FieldBody): Cloud reads the field (1: the map has a share here; the read holds the point's place
        // across the body, the body's size and its top); the caller then takes the point's height in the body from the type's outline at h / read.Top (LayerTypeTable.FormHeight;
        // without an outline curve that quotient itself: the half ellipsoid) and asks Body, which says whether the point lies within the body's reach.
        // driftEastM, driftNorthM: the layer's drift (CloudFieldGpu.DriftOf; WOLKEN-KONZEPT F3): the field is read at the place minus it, as the shader reads it.
        // flowX, flowY (WOLKEN-KONZEPT N3): the class's band's doubled-angle vector at the point (CloudFlow.Sample); NaN: no flow texture (the global street direction above).
        // A class with a stretch above 1 is then read about its anchors (CloudFlow.AnchoredChannels), the drift wrapped to the anchors' period.
        // windE, windN (WOLKEN-KONZEPT N2): the class's band's wind at the point (m/s, CloudFlow.CurrentWind); NaN: none (the drift above). Given, the field is carried by it in
        // two phases at the life clock lifeT (CloudFieldDrift.LifeSeconds) and the drift is not used.
        internal static int Cloud(Living field, float[] cls, double windCos, double windSin, double cov, double coverage, double edge, double amount, double u, double v,
                                  double rm, double typeHeightM, out CloudCells.CellRead read, double driftEastM = 0.0, double driftNorthM = 0.0,
                                  double flowX = double.NaN, double flowY = 0.0, double windE = double.NaN, double windN = 0.0, double lifeT = 0.0)
        {
            read.XBest = -1.0;
            read.RBest = 0.0;
            read.Core = 0.0;
            read.Hv = 0.0;
            read.Top = 1.0;
            read.SlopeInv = 1.0;
            read.Q = 0.0;
            read.Axis = 1.0;
            double f = CloudCells.Share(cov, coverage, edge, amount);
            if (f <= 0.0) return 0;
            double fField = f + Math.Max(cov + coverage - 1.0 - 0.5 * (edge + Math.Abs(amount)), 0.0);
            double lat = (0.5 - v) * Math.PI;
            double fu, fg, fb, gRaw, gradRaw, ccRaw;
            if (!double.IsNaN(windE))
            {
                // N2: carried by the band's wind at the place, two phases (CloudFlow.CarriedChannels); a stretched class with the flow about its anchors (N3)
                double xP = u * 2.0 * Math.PI * rm * Math.Max(Math.Cos(lat), 0.02), yP = lat * rm;
                bool anchored = !double.IsNaN(flowX) && cls[3] > 1f;
                double ac = 1.0, asn = 0.0, st = 1.0;
                if (anchored) CloudFlow.Axis(flowX, flowY, cls[3], out ac, out asn, out st);
                CloudFlow.CarriedChannels(field, xP, yP, cls, windE, windN, CloudFlow.PhasesAt(lifeT), anchored, ac, asn, st, windCos, windSin, out gRaw, out gradRaw, out ccRaw);
                Ranks(field, gRaw, gradRaw * gradRaw, ccRaw, out fu, out fg, out fb);
            }
            else if (!double.IsNaN(flowX) && cls[3] > 1f)
            {
                // N3: the anchored read along the place's axis
                double xA = u * 2.0 * Math.PI * rm * Math.Max(Math.Cos(lat), 0.02) - CloudFlow.WrapDrift(driftEastM, cls[2]), yA = lat * rm - CloudFlow.WrapDrift(driftNorthM, cls[2]);
                double ac, asn, st;
                CloudFlow.Axis(flowX, flowY, cls[3], out ac, out asn, out st);
                CloudFlow.AnchoredChannels(field, xA, yA, cls[2], ac, asn, st, out gRaw, out gradRaw, out ccRaw);
                Ranks(field, gRaw, gradRaw * gradRaw, ccRaw, out fu, out fg, out fb);
            }
            else
            {
                double xM = u * 2.0 * Math.PI * rm * Math.Max(Math.Cos(lat), 0.02) - driftEastM, yM = lat * rm - driftNorthM;
                double along = (xM * windCos + yM * windSin) / cls[3], across = -xM * windSin + yM * windCos;
                double px = along * windCos - across * windSin, py = along * windSin + across * windCos;
                // the living field (WOLKEN-KONZEPT F4): the raw channels at the life clock's phase, then the ranks
                double gx, gy;
                LifeChannels(field, px, py, cls[2], out gRaw, out gx, out gy, out ccRaw);
                gradRaw = Math.Sqrt(gx * gx + gy * gy);
                Ranks(field, gRaw, gx * gx + gy * gy, ccRaw, out fu, out fg, out fb);
            }
            double dm = (fField - fu) / Math.Max(fg * cls[2] * 0.001, 1e-6);
            double coreF = Clamp(0.5 * (cov + coverage - 1.0) + 0.35, 0.15, 0.5) * (1.0 + cls[1] * (1.0 - 2.0 * fb));
            // a sheet's top is its type's (WOLKEN-KONZEPT F5): it does not grow with the map's surplus
            bool sheet = IsSheet(cls);
            // ITEM 3.1, THE HEIGHT LAW (the I1 port; the shader's FieldCloud, line for line; HeightLaw): the top's share eta = c(a(f) g_C e(z_f - G)); it replaces
            // the gradient distance, the turret max, the heap's saddle and coreF / topF
            double zf = HeightLaw.Zf(f, fField);
            double kc = Math.Max(GradRmsPerM(field) * cls[2] * cls[0] * typeHeightM * 0.5, 1e-3);
            double gC = 1.0 + cls[1] * (1.0 - 2.0 * Phi(ccRaw));
            double aL = HeightLaw.A3Z(HeightLaw.Shared, zf, kc, HeightLaw.MeanTop);
            double dG = zf - gRaw, eL = HeightLaw.E(dG, kc);
            double etaX = aL * gC * eL;
            double eta = HeightLaw.Cap(etaX);
            // (outside the outline, d <= 0, eta is 0 and its surface is the base plane: no slope)
            double slope = dG > 0.0 ? typeHeightM * HeightLaw.CapD(etaX) * aL * gC * (dG + kc) / Math.Max(eL, 1e-4) * gradRaw * cls[2] * 0.001 : 0.0;
            read.SlopeInv = 1.0 / Math.Sqrt(1.0 + slope * slope);
            double topF = sheet ? 1.0 : Math.Max(eta, 1e-3);
            double semiH = Math.Max(topF * typeHeightM, 1.0), rC = cls[0] * semiH;
            // a sheet keeps its outline ramp (SheetCov) over the half width from the core strength, as before the height law (eta's radius goes to 0 at the rim)
            double rOutline = cls[0] * Math.Max(Clamp(coreF / 0.5, 0.15, 1.0) * typeHeightM, 1.0);
            double xv = 1.0 - Clamp(dm / rOutline, -2.0, 1.0);
            read.XBest = CloudCells.EdgeX * xv;
            read.RBest = rC / CloudCells.EdgeX;
            read.Core = coreF;
            read.Top = topF;
            // outside the outline eta is 0 and the depth is minus the height: the band softens the rim there as at every surface (no early out)
            return 1;
        }

        // The second step: the point's height in the body (hv, from the type's outline) and the reach test. 0: outside the body's reach (the read says "no body" then).
        // bodyBulge, band, fineGain: the layer's body numbers (the bulges' swing bounds the body's reach).
        internal static int Body(ref CloudCells.CellRead read, double hv, double typeHeightM, double bodyBulge, double band, double fineGain)
        {
            double semiH = Math.Max(read.Top * typeHeightM, 1.0), rC = read.RBest * CloudCells.EdgeX;
            double axis = Math.Min(rC, semiH);
            double swing = bodyBulge * axis * (0.5 + 0.5 * fineGain * (0.37 + 0.137));
            // item 3.1 (the I1 port; the shader's FieldBody): the depth below the height law's surface along its normal; the early out kept
            double q = (1.0 - hv) * read.Top * typeHeightM * read.SlopeInv;
            if (q + swing + 0.5 * Math.Max(band, 1.0) < 0.0)
            {
                read.XBest = -1.0;
                return 0;
            }
            read.Hv = hv;
            read.Q = q;
            read.Axis = axis;
            return 1;
        }

        // A SHEET's map value (WOLKEN-KONZEPT F5; the shader's FieldSheetCov), after Cloud returned 1: the field's distance from its outline raises the map value the type's map path
        // reads, from cRim at the outline (no noise value passes) to covFull at the body's semi-axis inside (aspect x the type's height). No body (Body is not asked).
        internal static double SheetCov(CloudCells.CellRead read, double cRim, double covFull)
        {
            double xv = read.XBest / CloudCells.EdgeX;
            return cRim + (covFull - cRim) * Clamp(1.0 - xv, 0.0, 1.0);
        }

        // The equivalent height of an outline's width share w (1: the whole footprint, 0: closed): the height of the half ellipsoid at which it is as wide.
        internal static double OutlineHeight(double w)
        {
            w = Clamp(w, 0.0, 1.0);
            return Math.Sqrt(1.0 - w * w);
        }

        private static double Clamp(double x, double a, double b)
        {
            return x < a ? a : x > b ? b : x;
        }

        // ---- the FFT ----

        private static void Fft2(double[] re, double[] im, int n, bool inverse)
        {
            double[] r = new double[n], i2 = new double[n];
            for (int row = 0; row < n; row++)
            {
                Array.Copy(re, row * n, r, 0, n);
                Array.Copy(im, row * n, i2, 0, n);
                Fft(r, i2, inverse);
                Array.Copy(r, 0, re, row * n, n);
                Array.Copy(i2, 0, im, row * n, n);
            }
            for (int col = 0; col < n; col++)
            {
                for (int row = 0; row < n; row++) { r[row] = re[row * n + col]; i2[row] = im[row * n + col]; }
                Fft(r, i2, inverse);
                for (int row = 0; row < n; row++) { re[row * n + col] = r[row]; im[row * n + col] = i2[row]; }
            }
        }

        // In place radix-2 FFT, the sign of the exponent + for the inverse (unnormalised: the field is ranked).
        private static void Fft(double[] re, double[] im, bool inverse)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    double t = re[i]; re[i] = re[j]; re[j] = t;
                    t = im[i]; im[i] = im[j]; im[j] = t;
                }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = 2.0 * Math.PI / len * (inverse ? 1.0 : -1.0);
                double wr = Math.Cos(ang), wi = Math.Sin(ang);
                for (int i = 0; i < n; i += len)
                {
                    double cr = 1.0, ci = 0.0;
                    for (int k = 0; k < len / 2; k++)
                    {
                        int a = i + k, b = i + k + len / 2;
                        double xr = re[b] * cr - im[b] * ci, xi = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - xr; im[b] = im[a] - xi;
                        re[a] += xr; im[a] += xi;
                        double nr = cr * wr - ci * wi;
                        ci = cr * wi + ci * wr;
                        cr = nr;
                    }
                }
            }
        }
    }
}
