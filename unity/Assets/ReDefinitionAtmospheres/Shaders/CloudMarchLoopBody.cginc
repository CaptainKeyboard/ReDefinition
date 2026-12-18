// F4's march, ONE ITERATION of the one-site loop (CloudMarchLoop.cginc MARCH_ONE_SITE). No include guard: included as the loop body by
// MarchPixel (CloudMarchLoop.cginc) and by the lane-compacted march MarchQueue (ReDefinitionAtmospheresFieldMarchBody.cginc, S0 P20 L4-2),
// so both run the same tokens per ray. The includer declares the loop state (L, seg, phase, k, which, kc, ks, t, tB, pred, dl, ts, geo,
// cosZ, clear, capped, the ray's d, b, xi, sA, sB, second, s2A, s2B, nMax, reqMax and, with MARCH_LIGHT_TAP, xPend, phasePend) and defines
//   MARCH_BODY_NEXT   ends this iteration (the next one follows)
//   MARCH_BODY_END    ends the ray's loop

#if defined(MARCH_WORK_COUNT)
        // S0 P20 R4 the loop's iterations (the lanes' work for the active-lane share; kernel MarchWork only)
        g_workIters += 1.0;
#endif
        if (phase == MARCH_PHASE_STEP && !(t < tB && L.n < nMax))
        {
            // the segment ends: its remainder in _MarchFloor2.y equal steps when N_max ended it, else the next segment
            if (seg >= 0 && t < tB)
            {
                capped = true;
                phase = MARCH_PHASE_CAP;
                ks = clamp((int)_MarchFloor2.y, 1, 16);
                dl = (tB - t) / ks;
                kc = 0;
            }
            else
            {
                seg += 1;
                if (seg == 0 && sB > sA)
                {
                    t = sA;
                    tB = sB;
                }
                else
                {
                    if (seg == 0) seg = 1;
                    if (seg == 1 && second && s2B > s2A)
                    {
                        t = s2A;
                        tB = s2B;
                    }
                    else MARCH_BODY_END;
                }
                pred = MARCH_FAR;
                MARCH_BODY_NEXT;
            }
        }
        if (phase == MARCH_PHASE_STEP)
        {
            // Local up at t for the vertical bound (c).
            float3 pc = (_MarchCamHi.xyz + t * d) + _MarchCamLo.xyz;
            cosZ = dot(d, pc) * rsqrt(max(dot(pc, pc), 1.0));
            float bB, bC;
            MarchGeometricBounds(t, cosZ, bB, bC);
            geo = min(bB, bC);
            float dl0 = min(min(geo, pred), tB - t);
            float fl = min(MarchFloor(t, L.m, cosZ), tB - t);
            // after a clear sample (no prediction) the floor is the clear-air floor
            if (pred >= 0.5 * MARCH_FAR) fl = min(max(fl, _MarchFloor2.x), tB - t);
            dl = max(dl0, fl);
            // Which bound set the step (debug counts): floor and segment end are left uncounted.
            which = 0;
            if (!(fl > dl0) && min(geo, pred) <= tB - t)
                which = pred < geo ? 1 : (bB <= bC ? 2 : 3);
            else if (fl > dl0)
                which = 4;
            k = 0;
        }
        bool tap = phase == MARCH_PHASE_LIGHT;
        if (!tap) ts = t + xi * dl;
#ifdef MARCH_RAY_T
        // FS18 (3) the ray's transmittance before this query (the field's billow T cut)
        MARCH_RAY_T(tap, CoverageMarchExpectedTransmittance(L.s));
#endif
        bool any;
        // THE ONE FIELD QUERY of the iteration (the march sample, or the light's near tap in the light phase)
        CoverageSample x = MARCH_QUERY_SITE(tap, ts, d, b, dl, any);
#if defined(MARCH_LIGHT_TAP)
        if (tap)
        {
            // the tap's result for J (FS12: a J's tap points are consecutive light-phase iterations; the loop stays in the light phase while
            // MARCH_LIGHT_TAP_DONE reports more); then the waiting sample is applied below in the phase it came from
            if (MARCH_LIGHT_TAP_DONE(x, ts)) MARCH_BODY_NEXT;
            x = xPend;
            any = true;
            phase = phasePend;
        }
        else
#endif
        {
            L.n += 1.0;
#if defined(MARCH_WORK_COUNT)
            if (any) g_workCloudy += 1.0;
#endif
            if (phase == MARCH_PHASE_REQUERY) L.bound.x += 1.0;
#ifdef MARCH_CLEAR_DISTANCE
            // A clear first sample: the proven cloud-free distance around it (read before any re-query replaces the query's state).
            if (phase == MARCH_PHASE_STEP) clear = any ? 0.0 : MARCH_CLEAR_DISTANCE(ts, d, b);
#endif
            if (phase != MARCH_PHASE_CAP && any && k < reqMax)
            {
                // (a) with this sample; a step that overshoots alpha_max is shortened and queried again in the next iteration
                float lo2 = min(MarchFloor(t, L.m, cosZ), dl);
                float bound = max(MarchOpacityBound(x, lo2, dl), lo2);
                bool keep = bound >= 0.999 * dl || L.n >= nMax;
                // FS5 (6): under the closed-form rule the step is kept unless its true opacity exceeds kappa alpha_max (a LARGE overshoot)
                if (!keep && _MarchRequery.x > 0.5 && MarchStepOpacity(x, dl) <= _MarchRequery.y * _MarchStep.x) keep = true;
                if (!keep)
                {
                    dl = bound;
                    which = 1;
                    k += 1;
                    phase = MARCH_PHASE_REQUERY;
                    MARCH_BODY_NEXT;
                }
            }
#if defined(MARCH_LIGHT_TAP)
            // the kept cloudy sample's J: a new J with a near tap waits for the tap query in the next iteration
#ifdef MARCH_LIGHT_WEIGHT
            // FS18 (1) its weight in the pixel for the light's weight-based reuse
            if (any) MARCH_LIGHT_WEIGHT(x, dl, CoverageMarchExpectedTransmittance(L.s));
#endif
            if (any && MARCH_LIGHT_PREPARE(ts, d, b))
            {
                xPend = x;
                phasePend = phase;
                phase = MARCH_PHASE_LIGHT;
                MARCH_BODY_NEXT;
            }
#endif
        }
        if (phase != MARCH_PHASE_CAP)
        {
            if (which == 1) L.bound.y += 1.0;
            else if (which == 2) L.bound.z += 1.0;
            else if (which == 3) L.bound.w += 1.0;
            else if (which == 4) L.bound2.x += 1.0;
            else L.bound2.y += 1.0;
        }
        float h = MarchAltitude(ts, b);
        float mBefore = L.m;
        MarchApply(L, x, any, ts, h, dl, d, b, cosZ);
#ifdef MARCH_STUB_STEP
        // the budget gate's stubs of the planned per-step work (CloudDensityField.cginc FieldBudgetStub; off: one uniform branch)
        MARCH_STUB_STEP(ts, dl, CoverageMarchExpectedTransmittance(L.s), d);
#endif
        if (phase == MARCH_PHASE_CAP)
        {
            t += dl;
            kc += 1;
            // the remainder is integrated: the segment ends
            if (kc >= ks)
            {
                t = tB;
                phase = MARCH_PHASE_STEP;
            }
        }
        else
        {
            MarchQuietUpdate(L, L.m - mBefore, dl);
#ifdef MARCH_CLEAR_DISTANCE
            if (ts + clear > t + dl) L.bound2.z += 1.0;
            t = max(t + dl, ts + clear);
#else
            t += dl;
#endif
            // Prediction for the next step: the bound of this sample (cloud persists), else the geometric bound alone.
            pred = any ? max(MarchOpacityBound(x, min(MarchFloor(t, L.m, cosZ), geo), geo), MarchFloor(t, L.m, cosZ)) : MARCH_FAR;
            phase = MARCH_PHASE_STEP;
        }
        // NaN-safe stop (FS4-PLAUSIBILITY): a NaN transmittance ends the march instead of running to N_max
        if (!(CoverageMarchExpectedTransmittance(L.s) >= _MarchLimits.y)) MARCH_BODY_END;
