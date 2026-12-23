namespace ReDefinition.Atmospheres.GameWeather
{
    // GF5 (global-feed DESIGN 4 GF5, DECISIONS D-BODY-1 multi-planet: one parameterised code for every body) WHICH BODY HAS THE WEATHER.
    // Engine-free (the bodies are compared by reference): WeatherHost asks it every tick, the readers follow WeatherHost.Body.
    //   - first bind: in flight the active body when it has an atmosphere, else the home body; in the tracking station the home body;
    //   - in flight, the active body changed (an SOI change, a switch to a vessel elsewhere) to another body WITH an atmosphere: REBIND (the
    //     host releases the renderer, the generator, its warp tier and the feed, resets the chart's anchor and builds the field anew for that
    //     body: thermal probe, the body's terrain raster gate, the field's tables keyed by the body's facts, its own generator); while a field
    //     build runs on the worker the rebind WAITS for it (a worker is never abandoned mid-build);
    //   - an active body WITHOUT an atmosphere: KEEP the binding (nothing is drawn there: the host draws only while the active body is the
    //     bound one), so a trip to an airless moon and back costs no rebuild;
    //   - the tracking station: the host passes the HOME body as the active one (GF-PKG-4 code check F2: the station draws the home body),
    //     so a binding a flight left on another body rebinds home.
    // A bound body whose weather the generator refuses (BodyWeather: no dynamics table, a refused composition, the GPU slot ring) draws
    // nothing (S0FieldHost's BodyOff), never the painted stub.
    internal static class S0BodyBinding
    {
        internal enum Step { Keep, Rebind, Wait }

        // The body a first bind takes.
        internal static object FirstBody(bool inFlight, object active, bool activeHasAtmosphere, object home)
        {
            return inFlight && active != null && activeHasAtmosphere ? active : home;
        }

        // The step for the bound body against the active one (workerBusy: a field build runs on the worker).
        internal static Step Next(bool inFlight, object bound, object active, bool activeHasAtmosphere, bool workerBusy)
        {
            if (!inFlight || bound == null || active == null || ReferenceEquals(bound, active) || !activeHasAtmosphere) return Step.Keep;
            return workerBusy ? Step.Wait : Step.Rebind;
        }
    }
}
