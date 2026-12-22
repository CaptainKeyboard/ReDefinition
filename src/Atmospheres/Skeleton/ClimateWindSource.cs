namespace ReDefinition.Atmospheres.Skeleton
{
    // THE SOURCED CLIMATOLOGICAL WIND OF THE EARTH DYNAMICS REFERENCE (D-GF-123; R18-STEER-WIND-SOURCES.md): the annual zonal-mean wind,
    // both hemispheres averaged, every 2.5 deg from the equator to the pole. Read by WindClimatology (parsed once per reference table);
    // ClimateWindRows maps it onto a body's four I1 wind heights.
    // SOURCE [SRC]: NCEP/NCAR Reanalysis 1 (Kalnay et al. 1996, Bull. Amer. Meteor. Soc. 77, 437-471), long-term monthly means 1991-2020,
    // NOAA PSL (data public domain; "NCEP-NCAR Reanalysis 1 data provided by the NOAA PSL, Boulder, Colorado, USA, from their website at
    // https://psl.noaa.gov"). Read 2026-12-22 through the PSL THREDDS OPeNDAP ASCII service:
    //   https://psl.noaa.gov/thredds/dodsC/Datasets/ncep.reanalysis.derived/pressure/uwnd.mon.ltm.1991-2020.nc.ascii?uwnd[0:11][0:9][0:72][0:143]
    //   https://psl.noaa.gov/thredds/dodsC/Datasets/ncep.reanalysis.derived/pressure/vwnd.mon.ltm.1991-2020.nc.ascii?vwnd[0:11][0:9][0:72][0:143]
    //   https://psl.noaa.gov/thredds/dodsC/Datasets/ncep.reanalysis.derived/surface/pres.mon.ltm.1991-2020.nc.ascii?pres[0:11][0:72][0:143]
    //   https://psl.noaa.gov/thredds/dodsC/Datasets/ncep.reanalysis.derived/surface_gauss/uwnd.10m.mon.ltm.1991-2020.nc.ascii?uwnd[0:11][0:93][0:191]
    //   https://psl.noaa.gov/thredds/dodsC/Datasets/ncep.reanalysis.derived/surface_gauss/vwnd.10m.mon.ltm.1991-2020.nc.ascii?vwnd[0:11][0:93][0:191]
    // THE MEAN SQUARE 10 m SPEED OVER SEA (D-GF-134; the bulk flux's U^2 = |V|^2 + R): the 6-hourly INSTANTANEOUS 10 m winds of the same
    // reanalysis, 1991-2020, every 73rd 6-hourly step of each year (20-21 per year, the hour of day cycling 0 / 6 / 12 / 18), read 2026-12-22:
    //   https://psl.noaa.gov/thredds/dodsC/Datasets/ncep.reanalysis/surface_gauss/uwnd.10m.gauss.<year>.nc.ascii?uwnd[0:73:1459][0:93][0:191]
    //   (vwnd.10m.gauss.<year>.nc likewise; leap years [0:73:1463]); the sea mask land.sfc.gauss.nc (land < 0.5 = sea)
    // reduced by us: the mean of u^2 + v^2 over the sea points and the samples of a Gaussian row, linear in latitude onto the 2.5 deg rows, both
    // hemispheres pooled by their sea-point counts (m^2/s^2, rounded to 0.1). Checked against SURFACE-WIND-CHECK (3)'s 2-year values (2000,
    // 2010): within 5 % at 10-50 deg (e.g. 45 deg 100.0 here, 99.1 there).
    // (pressure levels 1000, 925, 850, 700, 600, 500, 400, 300, 250, 200 hPa on the 2.5 deg grid; 10 m on the T62 Gaussian grid 94 x 192).
    // REDUCTION (ours, 2026-12-22): pressure levels: the POOLED mean over every (month, longitude) point of a latitude where the level lies
    // above the ground (level pressure < the same month's mean surface pressure, pres.mon.ltm), so no extrapolated below-ground value enters;
    // a latitude with no above-ground point in one hemisphere takes the other hemisphere's value alone (at 1000 hPa the southern hemisphere
    // drops out near 60 deg S, where the mean surface pressure is below 1000 hPa; at 925-700 hPa poleward of ~67 deg S over Antarctica; these
    // polar rows rest on few points; no wind level reaches the 1000 hPa row). 10 m u and v: the mean over months and longitudes on the
    // Gaussian rows, linear in latitude onto the 2.5 deg rows, 0 at the pole (the zonal mean of a vector there). Both hemispheres:
    // u = (u(phi) + u(-phi)) / 2; v POLEWARD-positive = (v(phi) - v(-phi)) / 2 (so v is 0 at the equator by construction). Values in m/s,
    // rounded to 0.01 (the file's stated precision 2).
    // FORMAT: one row per ';': the component (u east, v poleward, m2 the mean square speed), the level ("10m" or hPa; m2 only at 10m), then
    // 37 values at 0, 2.5, ..., 90 deg.
    // Check against R18-STEER-WIND-SOURCES.md (1), which reduced the same file without the above-ground mask: 700 hPa 45 / 50 deg 11.3 / 11.3
    // there, 11.22 / 11.34 here.
    internal static class ClimateWindSource
    {
        internal const string Rows =
            "u 10m -1.45 -1.48 -1.67 -2.13 -2.75 -3.32 -3.54 -3.56 -3.41 -3.03 -2.40 -1.59 -0.67 0.25 1.05 1.80 2.51 3.12 3.65 4.03 4.23 4.19 3.95 3.44 2.62 1.59 0.38 -0.58 -0.96 -1.03 -0.74 -0.29 -0.03 -0.24 -1.01 -1.13 0.00;"
            + "u 1000 -2.22 -2.15 -2.36 -2.98 -3.86 -4.71 -5.26 -5.20 -5.05 -4.53 -3.53 -2.30 -0.87 0.46 1.70 2.84 3.78 4.54 5.04 5.47 5.55 5.26 4.81 4.15 1.09 0.36 -0.98 -0.14 -0.60 -0.46 0.50 1.32 0.60 -2.22 0.32 0.02 0.01;"
            + "u 925 -3.10 -3.01 -2.95 -3.36 -4.17 -4.93 -5.12 -4.92 -4.52 -3.87 -2.82 -1.50 0.00 1.57 3.01 4.26 5.31 6.13 6.82 7.35 7.56 7.37 6.91 6.13 4.95 3.33 1.44 0.86 -0.17 -0.78 -0.87 -0.54 -1.07 -2.14 0.41 0.05 0.01;"
            + "u 850 -3.44 -3.36 -3.26 -3.35 -3.74 -4.15 -4.23 -3.91 -3.26 -2.41 -1.30 0.12 1.62 3.06 4.42 5.63 6.62 7.46 8.04 8.53 8.66 8.36 7.79 7.01 5.86 4.28 2.40 0.99 0.38 -0.11 -0.75 -0.11 -0.66 -1.80 -3.30 0.03 0.01;"
            + "u 700 -4.07 -4.11 -4.16 -4.10 -3.90 -3.53 -2.91 -1.89 -0.59 0.83 2.29 3.74 5.17 6.51 7.72 8.75 9.70 10.61 11.22 11.45 11.34 10.90 10.14 9.11 7.83 6.32 4.57 2.72 1.36 0.81 1.04 1.18 1.08 -0.19 -1.91 -3.06 0.01;"
            + "u 600 -4.28 -4.32 -4.34 -4.18 -3.72 -2.95 -1.81 -0.31 1.48 3.34 5.07 6.58 7.93 9.21 10.30 11.15 12.19 13.07 13.59 13.69 13.42 12.84 11.94 10.74 9.30 7.72 6.01 4.26 2.77 1.94 1.88 2.03 1.76 0.81 -0.12 -0.42 0.01;"
            + "u 500 -4.54 -4.54 -4.45 -4.11 -3.35 -2.12 -0.40 1.73 4.11 6.46 8.49 10.08 11.27 12.25 13.19 14.15 15.05 15.75 16.16 16.18 15.81 15.06 13.99 12.64 11.05 9.28 7.51 5.89 4.56 3.66 3.24 3.01 2.46 1.39 0.27 -0.21 0.01;"
            + "u 400 -4.47 -4.40 -4.07 -3.29 -1.95 -0.08 2.26 4.99 7.91 10.71 13.03 14.66 15.68 16.38 17.06 17.77 18.44 18.93 19.19 19.12 18.64 17.72 16.47 14.93 13.13 11.16 9.25 7.62 6.33 5.35 4.65 4.08 3.25 2.00 0.71 0.02 0.01;"
            + "u 300 -3.92 -3.72 -3.06 -1.79 0.15 2.70 5.74 9.12 12.63 15.98 18.77 20.70 21.71 22.10 22.27 22.48 22.73 22.90 22.88 22.59 21.92 20.82 19.34 17.55 15.54 13.39 11.32 9.51 8.03 6.85 5.90 5.01 3.96 2.66 1.36 0.46 0.01;"
            + "u 250 -3.65 -3.42 -2.63 -1.12 1.15 4.06 7.43 11.14 14.99 18.70 21.86 24.11 25.28 25.57 25.42 25.23 25.11 24.97 24.66 24.11 23.25 22.01 20.41 18.53 16.47 14.32 12.21 10.27 8.63 7.31 6.24 5.26 4.15 2.87 1.60 0.64 0.01;"
            + "u 200 -3.65 -3.39 -2.49 -0.77 1.78 4.98 8.62 12.57 16.67 20.63 24.06 26.55 27.87 28.12 27.69 27.05 26.47 25.91 25.25 24.41 23.35 22.04 20.49 18.72 16.80 14.77 12.73 10.81 9.12 7.70 6.51 5.41 4.25 2.97 1.73 0.74 0.01;"
            + "v 10m 0.00 -0.20 -0.57 -0.96 -1.29 -1.47 -1.52 -1.53 -1.48 -1.32 -1.06 -0.77 -0.50 -0.26 -0.01 0.22 0.40 0.61 0.84 1.03 1.20 1.24 1.10 0.91 0.60 0.27 -0.17 -0.70 -1.03 -1.13 -0.88 -0.45 -0.19 -0.21 -0.74 -0.87 0.00;"
            + "v 1000 0.00 -0.34 -0.82 -1.41 -1.86 -2.12 -2.21 -2.19 -2.06 -1.69 -1.29 -0.83 -0.47 -0.15 0.18 0.52 0.77 1.08 1.32 1.57 1.71 1.68 1.42 1.07 0.22 -0.48 -1.79 -1.07 0.19 -0.49 -1.89 -3.04 -2.66 -2.18 0.20 0.08 0.01;"
            + "v 925 0.00 -0.19 -0.43 -0.72 -0.91 -1.01 -1.01 -0.98 -0.92 -0.78 -0.58 -0.34 -0.07 0.12 0.29 0.41 0.53 0.63 0.73 0.80 0.84 0.82 0.77 0.62 0.43 0.24 -0.15 -0.21 -0.45 -0.52 -0.80 -1.17 -1.51 -1.41 0.03 -0.01 0.01;"
            + "v 850 0.00 0.05 0.08 0.04 -0.03 -0.11 -0.17 -0.19 -0.18 -0.14 -0.10 -0.04 0.02 0.06 0.07 0.11 0.14 0.15 0.15 0.18 0.17 0.14 0.07 0.03 0.04 0.03 -0.13 -0.34 -0.37 -0.24 -0.41 -0.61 -0.50 -0.82 -1.52 -0.08 0.01;"
            + "v 700 0.00 -0.09 -0.13 -0.12 -0.10 -0.08 -0.08 -0.04 0.00 0.04 0.06 0.09 0.07 0.08 0.07 0.07 0.05 0.05 0.03 -0.01 -0.02 0.00 -0.02 -0.06 -0.05 0.03 0.05 -0.13 -0.36 -0.42 -0.40 0.14 0.27 0.30 0.19 0.63 0.01;"
            + "v 600 0.00 -0.03 -0.06 -0.10 -0.12 -0.13 -0.11 -0.07 -0.04 -0.02 0.00 0.05 0.07 0.07 0.06 0.03 0.00 0.00 -0.01 -0.04 -0.06 -0.06 -0.06 -0.05 -0.04 -0.02 0.01 0.04 0.05 0.05 0.04 0.03 0.01 0.11 0.02 0.02 0.00;"
            + "v 500 0.00 0.00 -0.02 -0.05 -0.09 -0.10 -0.09 -0.06 -0.02 0.00 0.01 0.02 0.04 0.05 0.03 0.01 -0.02 -0.03 -0.06 -0.08 -0.11 -0.11 -0.10 -0.08 -0.06 -0.01 0.04 0.08 0.10 0.10 0.10 0.07 0.03 -0.01 -0.03 -0.03 0.00;"
            + "v 400 0.00 0.01 0.03 0.04 0.04 0.03 0.02 0.04 0.07 0.09 0.09 0.07 0.05 0.03 0.01 -0.02 -0.05 -0.08 -0.12 -0.16 -0.18 -0.18 -0.16 -0.12 -0.06 0.01 0.08 0.14 0.17 0.16 0.13 0.10 0.06 0.01 -0.02 -0.02 0.00;"
            + "v 300 0.00 0.06 0.10 0.12 0.15 0.20 0.25 0.27 0.26 0.25 0.21 0.16 0.09 0.01 -0.06 -0.12 -0.16 -0.21 -0.25 -0.29 -0.30 -0.27 -0.21 -0.15 -0.06 0.03 0.12 0.19 0.22 0.21 0.18 0.13 0.07 0.01 -0.03 -0.03 0.00;"
            + "v 250 0.00 0.09 0.22 0.37 0.51 0.60 0.62 0.58 0.50 0.39 0.28 0.16 0.04 -0.08 -0.19 -0.25 -0.30 -0.33 -0.37 -0.39 -0.37 -0.32 -0.25 -0.17 -0.09 0.00 0.08 0.14 0.17 0.17 0.15 0.10 0.05 0.00 -0.03 -0.02 0.00;"
            + "v 200 0.00 0.18 0.45 0.80 1.11 1.26 1.24 1.09 0.86 0.60 0.34 0.10 -0.10 -0.26 -0.37 -0.42 -0.43 -0.44 -0.44 -0.43 -0.38 -0.32 -0.26 -0.19 -0.12 -0.05 0.02 0.07 0.10 0.11 0.10 0.07 0.03 -0.01 -0.04 -0.03 0.00;"
            + "m2 10m 23.9 25.1 28.8 35.7 42.6 48.3 51.1 51.0 49.8 48.9 47.9 48.5 51.4 57.0 63.9 72.8 81.6 89.6 100.0 110.0 115.6 117.9 112.4 103.4 92.4 77.3 64.2 54.5 48.8 44.3 41.4 36.1 32.1 31.8 32.2 30.5 32.0;";
    }
}
