# P22 round 2: the Ns ascent closure

D-P22-R2-2. The Ns rain law keeps P2-v4 R21 ("rate = efficiency x condensation"):

    r_Ns = K x rho x (q_s(Ns base) - q_s(Ns top)) x 3600   [mm/h]

- q_s and rho come from the body's own column (`RegimeDiagnosis.NsRainMmH`: `Qs`, `ColumnT`, `PressureHpa`, the composition's R_d;
  rho at the middle height of the Ns layer).
- K (m/s) stands for R21's efficiency x w_mid. The skeleton's frontal ascent at L0 is about 30 times too weak (R17 / WP5), so this
  one input is bridged by a closure.
- K is closed ONCE: on Earth's tropical column the law gives the stratiform conditional rain rate of Schumacher and Houze 2003,
  Table 1 (1.8 mm/h, TRMM PR, 20N-20S).
- Exit: K becomes efficiency x w_mid once R17 / WP5 sources the frontal ascent. That exit re-validates the T1-4 Ns amount and the
  T1-3 occurrence.

## Earth's tropical column

`earth_tropical_column.txt` holds the area-weighted (cos lat) mean temperature and geopotential height at eight pressure levels
(1000-300 hPa).

- Grid points: 20S-20N over the ocean (NCEP land mask).
- Data: NCEP/NCAR Reanalysis 1, MAM and SON 2013-2022, four samples a day (7 320 time steps).
- Source files: the P21D cache (`ncep_<year>_<season>.npz`, `profile_hgt_<year>_<season>.npy`, `upper200_<year>_<season>.npz`,
  `surface.npz`).
- Reproduction: `python tools/p22_ns_closure.py CACHE OUT.txt`.
- Data provided by the NOAA PSL, Boulder, Colorado, USA, from their website at https://psl.noaa.gov.

## The closure

`P22RainLawTests.TheNsAscentConstantIsClosedOnEarthsTropicalColumn` builds the column from the table and runs the generator's own
law on it.

- Column construction: T and ln p linear in height between the levels, through `GeneratorColumn.FromFunctions`.
- Layer: the Ns layer from 900 m to 6 000 m.
- Result: K = 0.05335 m/s. The column gives T 293.3 K at the base and 267.3 K at the top.
- Check: `RegimeReference.NsAscentK` = 0.05335 gives 1.800 mm/h (test bar 0.1 %).

## Labels

- 1.8 mm/h: [SRC] tropical value. Applying it at all latitudes through K is [CLAUDE] and Earth-interim.
- The constant rate of design rev 3 was rejected (DESIGN-CHECK-REV3.md R1): it made the coldest band rain most.
- With the column law, the rate falls with the column's moisture. On Kerbin: 3.4 mm/h at the equator, 0.25 mm/h at 55 deg
  (`TheNsRateFollowsTheBodysColumnMoisture`).
