# P21D-2 climate response

The generator uses two quantities. The first is the probability that a
current parcel has positive moist static energy excess over saturated air
5 km above the local surface. The second is the expected activation
conditional on a positive excess. The product is bounded by the first
quantity, which preserves the exact pre-rejection test. The conditional
quantity is also used for the top of an active cell. Both GPU hosts read
the same body-specific coefficients as the cell list.

## Reproduction

Run from the repository root with Python 3.12, NumPy, netCDF4 and Node.js
24 on a little-endian machine. Use a fresh cache path. The NOAA inputs
occupy about 10 GB and intermediates another 13 GB. Existing per-year
outputs are protected against replacement. A subset can be prepared with
`--years 2013 2014`. Prepare each year once before fitting.

```text
python tools/p21d_transport.py ROOT
python tools/p21d_transport.py ROOT --digest
python tools/p21d_transport.py ROOT --fit
python tools/p21d_spatial_response.py ROOT --csharp OUT.cs
python tools/p21d_earth_closure.py --cache ROOT/ncep --spatial ROOT --wwlln RESEARCH --check --match-years
```

Compare OUT.cs with src/Atmospheres/Moisture/DeepResponseData.g.cs.
The source is [NCEP/NCAR Reanalysis 1](https://psl.noaa.gov/data/gridded/data.ncep.reanalysis.html),
provided by NOAA PSL, Boulder, Colorado, USA. The decoded input hash
covers 81 files in fixed order. The C# hash is for LF line endings.

| SHA-256 | Value |
|---|---|
| Input arrays | `0172f4d0c908ecb1afe1f78c7b2226966fd86ffd454cb51ea9d5ebe71e9a342f` |
| C# output | `8e80a4ced4c8c19f55fe1455063f75c1954f9803c319d53b54eff24c75d8df84` |

Only the last command consumes the separate research observations.
See p21d_earth_closure.py for the WWLLN attribution and file names.
The fixed target uses 2023 and 2024. The additional matched comparison
uses 2013 through 2022. All nine absolute-latitude bands contribute to
the normalization, with fractional area at row boundaries.

## Reference calculation

1. Use the same 2013–2022 March–May and September–November fields as
   p21d_trigger_spread.py. The 10 pressure levels up to 200 hPa cover
   the 5 km comparison above mountain terrain. Surface specific humidity
   follows the generator's water saturation convention.
2. For each positive event sample the three arrival humidities and build
   a histogram of intermediate relative humidity between the first two
   levels. Condition on surface type, lower humidities and lapse. Ascend
   along eight intervals from the lifting condensation level to 5 km.
   The plume model assumes a 150 m initial radius, ten degree half angle
   and dilution 0.2 divided by radius. Use positive endpoint buoyancy,
   integrated positive net work and available liquid to estimate potential
   transport. Multiply by column saturation fraction. The launch cost to
   cloud base is omitted. This is a model of potential transport.
3. Hold out each year in turn. Use the remaining nine for the histogram,
   the area-weighted transport lookup in 2.5 kJ/kg, 0.05 column humidity
   and 5 K temperature bins, and the seasonal trend. For permanent equinox
   demand remove the quadratic day-of-season trend, retain the site mean
   and use the seasonal mean comparison temperature. Supply actual
   positive cases as the available activation capacity.
4. The conversion to equivalent active lifetimes is an engineering
   assumption. Treat the existing 10 mm/h convective cell rate as peak
   transport and assume linear weighting by the cell's sinusoidal stage.
   Its normalized time integral is 2/pi. Convert kg/(m² s) by 3600 and
   divide by the mean effective rate. Cap at each site's capacity before
   pooling. The code does not establish a measured relation between
   liquid transport and surface rainfall. No change to precipitation,
   lifetime or full-drive density is implied.
5. For each surface group annual site means by excess and column fraction.
   Each site retains its relative frequency of positive events within
   its climate bin. Translate that frequency with the destination bin
   mean, cap at one and multiply by the destination conditional rate.
   Unsupported translations contribute zero. Sum by area and average
   the ten training tables. The zero-displacement control conserves
   global allocated mass. The table contains 7,231 nonzero values.
6. On Earth evaluate at zero displacement with the observed positive
   events of the excluded year. Apply no unresolved spread. Once
   interpolated, rates are quantized down to 1/1024 for the comparison.
   This checks activation given resolved weather. The year split is
   temporal and uses the same geographic grid.

## Body setup

Use 64 times on the raster lattice over 240 sidereal days and 1,024
equal-area samples per time, independent of the test time sequence.
Solve the nine band equations for an interpolated excess offset that
keeps the body's global mean and uses the reference meridional contrast.
Compute the surface-specific mean calm excess and humidity from local
terrain and water share. Bilinearly interpolate the response to the
displacement from the reference climate. Divide by the sampled current
positive probability, capped at one. Empty classes get zero. At runtime,
interpolate with the mirrored climate weights and clamp each class
before water mixing.

In this law current low humidity affects parcel excess. Middle and high
humidity enter the climate calculation. They no longer directly gate
individual free-cell births. The existing diagnostic moisture and rain
terms and the explicit forced-state blend remain separate.

The tests cover the original unbound bivariate reference, body setup,
climate table nodes and continuity, exact pre-rejection, cell counts,
and the actual advected spatial distribution. The unchanged band test
requires every ratio from 0–70 degrees to be in [0.70, 1.30].
