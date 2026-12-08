namespace ReDefinition.Atmospheres.Sites
{
    // Reference extinction of liquid cloud material from LWC and r_eff (.local/work/p1/WP3A-SOURCES.md section 4): sigma_ref = 3 LWC /
    // (2 rho_w r_eff) (large-droplet limit Q_ext = 2), rho_w = 1e6 g m-3. The body value is sigma_ref x s_v (ScaleSheet.ExtinctionPerM,
    // D9-TEXT E-a).
    internal static class CloudMaterial
    {
        internal const double WaterDensityGPerM3 = 1e6;

        // OPAC (Hess, Koepke, Schult 1998, BAMS 79, 831-844) Table 1a, model CUMA (cumulus maritime): r_eff 12.68 um, LWC 0.44 g m-3.
        internal const double CumulusMaritimeLwcGPerM3 = 0.44;
        internal const double CumulusMaritimeReffUm = 12.68;

        // OPAC Sect. 3a (stratocumulus: CUCP distribution with N = 400 cm-3): r_eff 4.00 um, LWC 0.092 g m-3.
        internal const double StratocumulusLwcGPerM3 = 0.092;
        internal const double StratocumulusReffUm = 4.00;

        // Single-scattering albedo of liquid cloud material at 550 nm (own value: liquid water absorbs negligibly at 550 nm; no read source in
        // WP3A; P5 owns omega0 per particle class).
        internal const float LiquidOmega0 = 1f;

        internal static double ExtinctionRefPerM(double lwcGPerM3, double reffUm)
        {
            return 3.0 * lwcGPerM3 / (2.0 * WaterDensityGPerM3 * reffUm * 1e-6);
        }

        internal static double CumulusMaritimeRefPerM { get { return ExtinctionRefPerM(CumulusMaritimeLwcGPerM3, CumulusMaritimeReffUm); } }

        internal static double StratocumulusRefPerM { get { return ExtinctionRefPerM(StratocumulusLwcGPerM3, StratocumulusReffUm); } }
    }
}
