using AgLibrary.Logging;
using OpenTK.Graphics.OpenGL;
using System;
using System.Collections.Generic;

namespace AgOpenGPS
{
    public enum SkipMode { Normal, Alternative, IgnoreWorkedTracks };

    public class CYouTurn
    {
        #region Fields
        //copy of the mainform address
        private readonly FormGPS mf;

        /// <summary>/// triggered right after youTurnTriggerPoint is set /// </summary>
        public bool isYouTurnTriggered, isGoingStraightThrough = false;

        /// <summary>
        /// REQ 2026-08-15-6: while OUR maneuver is running the active pass belongs to the
        /// turn - it is the turn that swaps the line (ApplyTriggerLineSwap). Guidance must
        /// not re-pick it from the vehicle position meanwhile, or the swap is overwritten
        /// within half a second and the line follows the vehicle instead of the plan.
        /// REQ 2026-08-15-7: the hold outlives an approach - the path ends AT the row, so at
        /// speed the vehicle is still settling onto it and the nearest pass is briefly the one
        /// NEXT to it (field 2026-08-15: "skoci na sljedecu ab liniju"). The pass is released
        /// once the vehicle really is on it, or once it has clearly gone somewhere else.
        /// </summary>
        public bool IsPassPinned
        {
            get
            {
                if (!mf.tnl.IsFeatureOn) return false;

                //REQ 2026-10-17-2: auto turn off = the plan is paused - the line follows the
                //vehicle again, a held target pass is let go (it was kept even with turns off)
                if (!isYouTurnBtnOn)
                {
                    approachHoldPass = false;
                    heldEntry = null;
                    return false;
                }

                if (isYouTurnTriggered) return true;
                if (!approachHoldPass) return false;

                //REQ 2026-08-15-7 (field 2026-08-15): the hold used to end on geometry - close
                //enough to the pass, or so far off that the driver had "clearly gone elsewhere".
                //That second escape is exactly what let the target line drift away while
                //manoeuvring in reverse. The driver's rule instead: once the target is set it
                //STAYS set until he drives it (the plan marks it worked at 50 %) or skips it.
                if (!mf.plan.IsRuntimeOn)
                {
                    approachHoldPass = false;
                    heldEntry = null;
                    return false;
                }

                if (heldEntry == null) heldEntry = mf.plan.CurrentEntry();

                if (heldEntry != null && (heldEntry.isWorked || heldEntry.isSkipped))
                {
                    approachHoldPass = false;
                    heldEntry = null;
                    Log.EventWriter("LineApproach: target pass done or skipped - pass released");
                    return false;
                }
                return true;
            }
        }

        /// <summary>
        /// The DIRECTION of travel along the line is pinned only while the maneuver itself
        /// runs. After it, the direction must be re-derived at once (that is what turned a
        /// finished approach into an instant U-turn), while the PASS stays held above.
        /// </summary>
        public bool IsDirPinned { get { return mf.tnl.IsFeatureOn && isYouTurnTriggered; } }

        /// <summary>  /// turning right or left?/// </summary>
        public bool isTurnLeft;
        private int semiCircleIndex = -1;

        /// <summary> /// Is the youturn button enabled? /// </summary>
        public bool isYouTurnBtnOn;

        public double youTurnRadius;

        public int rowSkipsWidth = 1, uTurnSmoothing;

        public bool previousBigSkip = true;
        public SkipMode skipMode = SkipMode.Normal;
        public int rowSkipsWidth2 = 3, turnSkips = 2;

        /// <summary>  /// distance from headland as offset where to start turn shape /// </summary>
        public int youTurnStartOffset;

        //guidance values
        public double distanceFromCurrentLine, uturnDistanceFromBoundary;

        /// <summary>
        /// What the tractor can physically do: bicycle model, R = wheelbase / tan(max steer).
        /// The radius travels with the implement now, and an implement can ask for a tighter turn
        /// than the tractor can drive - that would plan a turn nobody can follow. So this is the
        /// floor. No safety margin on top (decision 2026-08-12): the margin is that one does not
        /// drive at full lock anyway, and a second silent add-on would only hide the real number.
        /// </summary>
        public double MinTurnRadius()
        {
            double wb = Math.Abs(Properties.VehicleSettings.Default.setVehicle_wheelbase);
            double maxDeg = Math.Abs(Properties.VehicleSettings.Default.setVehicle_maxSteerAngle);
            if (wb < 0.1 || maxDeg < 1.0) return 0;      // profile not filled in - no opinion

            double r = wb / Math.Tan(maxDeg * Math.PI / 180.0);
            return r > 0 ? r : 0;
        }

        /// <summary>Implement's wish, never below what the tractor can drive.</summary>
        public double TurnRadius(double wanted)
        {
            double min = MinTurnRadius();
            return (min > 0 && wanted < min) ? min : wanted;
        }

        private int A, B;
        private bool isHeadingSameWay = true;
        public bool isTurnCreationTooClose = false, isTurnCreationNotCrossingError = false, turnTooCloseTrigger = false;

        public vec2 goalPointYT = new vec2(0, 0);
        public vec2 radiusPointYT = new vec2(0, 0);
        public double steerAngleYT, rEastYT, rNorthYT, ppRadiusYT;

        //list of points for scaled and rotated YouTurn line, used for pattern, dubins, abcurve, abline
        public List<vec3> ytList = new List<vec3>();
        private List<vec3> ytList2 = new List<vec3>();

        //next curve or line to build out turn and point over
        public List<vec3> nextCurve = new List<vec3>();

        //if we continue on the same line or change to the next one after the uTurn
        public bool isOutSameCurve;

        public int uTurnStyle = 0;

        /// <summary> style resolved for the current turn (turn limit lines can override) </summary>
        public int activeTurnStyle = 0;

        //is UTurn pattern in or out of bounds
        public bool isOutOfBounds = false;

        // turn-after-stop (turn limit lines): set once the vehicle has stopped near the
        // armed turn; the maneuver only fires after it then starts moving forward again
        public bool afterStopStopped = false;

        // turn limit lines: true when the pivot has driven PAST the armed turn start, so the
        // wheels would cross the line — the driver must reverse. Drawn red instead of green.
        public bool turnOvershot = false;

        // turn limit lines: true when the pivot is inside the trigger window, so the turn is
        // the NEXT thing that will happen (even while stopped) — drawn green so the driver
        // knows this is the moment to stop or to shuttle forward.
        public bool turnArmed = false;

        // turn-after-stop, field feedback 2026-07-27: reverse -> forward edge detector.
        // On some setups isReverse comes from an IMU/heading delta and chatters, so a
        // reverse only counts once it has been held for reverseDebounceSeconds.
        private bool reverseHeld;
        private DateTime reverseRawSince = DateTime.MaxValue;
        private const double reverseDebounceSeconds = 0.5;

        /// <summary>
        /// Feed the raw reverse flag once per position update. Returns true on the single
        /// update where a DEBOUNCED reverse has just been released into forward travel.
        /// Must be called every cycle (also when turn-after-stop is off) so the detector
        /// never sees a stale gap and reports a phantom edge.
        /// </summary>
        public bool UpdateReverseEdge(bool isReverseRaw)
        {
            if (isReverseRaw)
            {
                if (reverseRawSince == DateTime.MaxValue) reverseRawSince = DateTime.UtcNow;
                if (!reverseHeld
                    && (DateTime.UtcNow - reverseRawSince).TotalSeconds >= reverseDebounceSeconds)
                    reverseHeld = true;
                return false;
            }

            reverseRawSince = DateTime.MaxValue;
            if (!reverseHeld) return false;
            reverseHeld = false;
            return true;      // held reverse -> forward = the driver shuttled
        }

        //sequence of operations of finding the next turn 0 to 3
        public int youTurnPhase;

        // Returns 1 if the lines intersect, otherwis
        public double iE = 0, iN = 0;

        // the list of possible bounds points
        public List<CClose> turnClosestList = new List<CClose>();

        //point at the farthest turn segment from pivotAxle
        public CClose closestTurnPt = new CClose();

        //where the in and out tangents cross for Albin curve
        public CClose inClosestTurnPt = new CClose();
        public CClose outClosestTurnPt = new CClose();
        public CClose startOfTurnPt = new CClose();

        //how far should the distance between points on the uTurn be
        private double pointSpacing;

        // Saved state before YouTurnTrigger, used to restore on mid-turn cancel
        private int savedCurvePathsAway, savedABLinePathsAway;
        private bool savedCurveHeadingSameWay, savedABLineHeadingSameWay;
        private bool savedIsTurnLeft;
        private int savedRowSkipsWidth, savedTurnSkips;
        private bool savedPreviousBigSkip;
        #endregion

        //constructor
        public CYouTurn(FormGPS _f)
        {
            mf = _f;

            ytList.Capacity = 128;
            ReloadTurnSettings();
            Set_Alternate_skips();
        }

        /// <summary>
        /// Re-read everything the turn geometry is built from. Called on start AND after a
        /// profile switch (F51): the turn radii now live in the VEHICLE profile, so changing
        /// tractor has to change them here too - otherwise the new tractor keeps turning with
        /// the old one's radius.
        /// </summary>
        public void ReloadTurnSettings()
        {
            uturnDistanceFromBoundary = Properties.Settings.Default.set_youTurnDistanceFromBoundary;

            //how far before or after boundary line should turn happen
            youTurnStartOffset = Properties.Settings.Default.set_youTurnExtensionLength;

            rowSkipsWidth = Properties.Settings.Default.set_youSkipWidth;

            youTurnRadius = TurnRadius(Properties.ToolSettings.Default.setTurn_youTurnRadius);

            uTurnStyle = Properties.Settings.Default.set_uTurnStyle;
            activeTurnStyle = uTurnStyle;

            uTurnSmoothing = (int)Properties.Settings.Default.setAS_uTurnSmoothing;
        }

        #region Turn limit lines (NV custom)

        /// <summary>
        /// A turn path point is allowed inside the regular turn area OR inside the extra
        /// corridor up to a turn limit line (so the maneuver may use the road).
        /// </summary>
        private bool IsPointAllowedForTurn(vec3 pt)
        {
            // Stock drivable turn area, OR the extra strip out to a drawn turn limit line
            // (bounded so the maneuver can use the road up to the line but never run far).
            if (mf.bnd.IsPointInsideTurnArea(pt) == 0) return true;
            return mf.tnl.IsInAllowedExtension(pt);
        }

        /// <summary>
        /// Maneuver for the next turn: stock style unless the limit lines feature is on;
        /// then K primary = always K, combined = U-turn only when it fits between the
        /// turn line and the limit line.
        /// </summary>
        private int ResolveTurnStyle(bool isAB)
        {
            if (!mf.tnl.IsFeatureOn) return uTurnStyle;
            if (mf.tnl.isKPrimary) return 1;
            //combined: clean U (wide turn, drives out and loops back) when the next pass is far
            //enough; a K-turn is only for tight spacing (a K at wide spacing bites into the field)
            return DoesUTurnFit(isAB) ? 0 : 1;
        }

        /// <summary>
        /// Depth of the U-turn bulb beyond its start/end points for the current widths
        /// and skips (measured on a generated Dubins path), + 1 m safety.
        /// </summary>
        public double GetUTurnDepth()
        {
            double turnOffset = Math.Abs((mf.tool.width - mf.tool.overlap) * rowSkipsWidth)
                + Math.Abs(mf.tool.offset * 2.0);

            //wide turn = quarter circles in/out, depth is the radius
            if (turnOffset >= youTurnRadius * 2.0) return youTurnRadius + 1.0;

            CDubins.turningRadius = youTurnRadius;
            CDubins dubPath = new CDubins();
            List<vec3> pts = dubPath.GenerateDubins(new vec3(0, 0, 0), new vec3(turnOffset, 0, Math.PI));

            double depth = youTurnRadius;
            for (int i = 0; i < pts.Count; i++)
                if (pts[i].northing > depth) depth = pts[i].northing;
            return depth + 1.0;
        }

        //combined mode: a clean U-turn (wide turn) works when the spacing to the next pass is
        //at least the turn diameter (2 * radius). Below that a plain U would loop back on
        //itself, so a K-turn is used instead. (isAB kept for signature symmetry, unused.)
        private bool DoesUTurnFit(bool isAB)
        {
            double turnOffset = Math.Abs((mf.tool.width - mf.tool.overlap) * rowSkipsWidth)
                + Math.Abs(mf.tool.offset * 2.0);
            return turnOffset >= UWideThreshold;
        }

        // Per-vehicle turn-shape radii (Params tab). A stored 0 means "inherit the general
        // turn radius". Only consulted while the turn limit lines feature is on, so stock
        // youturn geometry is left exactly as it was.
        // REQ 2026-11-16-1 (user 16.11.): K and U share their parameters - the K's own exit radius is gone
        private double KExitRadius
        {
            get { PlanRadii(out double rOut, out _); return rOut; }
        }
        public double UOutRadius
        {
            get { double v = Properties.ToolSettings.Default.setTurn_U_exitRadius; return v > 0.5 ? TurnRadius(v) : youTurnRadius; }
        }
        public double UInRadius
        {
            get { double v = Properties.ToolSettings.Default.setTurn_U_entryRadius; return v > 0.5 ? TurnRadius(v) : youTurnRadius; }
        }

        // Spacing (turnOffset) at/above which a clean U-turn fits. Stock = 2x the general
        // radius; with the feature on it uses the actual U exit+entry radii, so a U with
        // e.g. 5 m + 4 m radii already fits at 9 m (not 16 m).
        private double UWideThreshold
        {
            get { return mf.tnl.IsFeatureOn ? UTurnMinWidth(turnPlanSpeed) : (youTurnRadius * 2.0); }
        }

        /// <summary>
        /// Lateral room a clean U-turn needs, for callers outside the turn builder (F50 min
        /// U-turn ordering). Same number the builder itself uses - there is no second idea of
        /// "does a U fit" anywhere.
        /// </summary>
        public double UTurnSpanNeeded { get { return UWideThreshold; } }

        #endregion

        //find next not worked lane after the defined lanes to skip
        private int GetNextNotWorkedTrack(bool isTurnLeft, int rowSkipsWidth, bool isAB)
        {
            int goalLane;

            if (isAB)
            {

                if ((isTurnLeft && !mf.ABLine.isHeadingSameWay) || (!isTurnLeft && mf.ABLine.isHeadingSameWay))
                    goalLane = mf.ABLine.howManyPathsAway + rowSkipsWidth;
                else
                    goalLane = mf.ABLine.howManyPathsAway - rowSkipsWidth;

                while (mf.trk.gArr[mf.trk.idx].workedTracks.Contains(goalLane))
                {
                    rowSkipsWidth++;
                    if ((isTurnLeft && !mf.ABLine.isHeadingSameWay) || (!isTurnLeft && mf.ABLine.isHeadingSameWay))
                        goalLane++;
                    else
                        goalLane--;
                }
            }
            else
            {
                if ((isTurnLeft && !mf.curve.isHeadingSameWay) || (!isTurnLeft && mf.curve.isHeadingSameWay))
                    goalLane = mf.curve.howManyPathsAway + rowSkipsWidth;
                else
                    goalLane = mf.curve.howManyPathsAway - rowSkipsWidth;

                while (mf.trk.gArr[mf.trk.idx].workedTracks.Contains(goalLane))
                {
                    rowSkipsWidth++;
                    if ((isTurnLeft && !mf.curve.isHeadingSameWay) || (!isTurnLeft && mf.curve.isHeadingSameWay))
                        goalLane++;
                    else
                        goalLane--;
                }
            }


            return rowSkipsWidth;
        }

        //Finds the point where an AB Curve crosses the turn line
        public bool BuildCurveDubinsYouTurn()
        {
            //if mode is skip workedTracks -> mark current track as worked if sections were on, then find next
            //REQ 2026-12-02-2 (rule B): without a plan worked passes are never offered, whatever the skip mode
            if (skipMode == SkipMode.IgnoreWorkedTracks || NoPlanAutoTurn)
            {
                // Mark the current track as worked only if sections were actually on
                if (mf.trk.idx >= 0 && mf.trk.idx < mf.trk.gArr.Count)
                {
                    if (mf.autoBtnState == btnStates.Auto || mf.manualBtnState == btnStates.On)
                    {
                        mf.trk.gArr[mf.trk.idx].workedTracks.Add(mf.curve.howManyPathsAway);
                    }
                }

                //REQ 2026-12-02-3: without a plan around the HUD skip (S, S+1, S-1 ... 5 either way), not only further out
                if (NoPlanAutoTurn)
                {
                    int lane = NoPlanPickLane(false);
                    if (lane < 0) return NoPlanNoTarget(Properties.Settings.Default.set_youSkipWidth - 1);
                    rowSkipsWidth = lane;
                }
                else rowSkipsWidth = GetNextNotWorkedTrack(isTurnLeft, Properties.Settings.Default.set_youSkipWidth, false);
            }

            //NV follow plan: the plan picks the next row - skip UI/modes are ignored
            //while ON. The plan only ever targets a pass that exists inside the field,
            //so when nothing is left to do on this track we must NOT fall through to the
            //stock skip (it extrapolates onto a lane outside the boundary). Abort the
            //turn instead - the vehicle just runs out at the boundary.
            if (mf.plan.IsRuntimeOn)
            {
                //manual-flex pause: the wedge end is driven by hand - no automatic
                //turns until the driver picks up the dashed resume pass
                if (mf.plan.isFlexPause)
                {
                    ResetCreatedYouTurn();
                    return false;
                }

                if (mf.plan.TryNextTarget(mf.curve.howManyPathsAway, out int planTargetC)
                    && mf.plan.IsTargetReachable(planTargetC, youTurnRadius))
                {
                    int delta = planTargetC - mf.curve.howManyPathsAway;
                    isTurnLeft = delta > 0 ? !mf.curve.isHeadingSameWay : mf.curve.isHeadingSameWay;
                    rowSkipsWidth = Math.Abs(delta);
                    crossSwitchTrack = null;
                    crossTurnOffset = 0;
                }
                //F50 orchard: the next pass lives on ANOTHER track - aim the same
                //U/K maneuver at its strip and switch tracks when the turn completes
                else if (mf.plan.TryNextTargetCross(out CTrk crossTrk, out double dRight)
                    && Math.Abs(dRight) > 1.0 && Math.Abs(dRight) < 40.0)
                {
                    isTurnLeft = dRight < 0;
                    crossTurnOffset = Math.Abs(dRight);
                    crossSwitchTrack = crossTrk;
                    rowSkipsWidth = 1;
                }
                else
                {
                    //no target left, or the wedge cut the next pass short of a turn
                    //anchor: hand the area to the driver when a manual resume pass
                    //exists, otherwise plain abort (vehicle runs out at the boundary)
                    mf.plan.TryEnterFlexPause();
                    ResetCreatedYouTurn();
                    return false;
                }
            }

            //TODO: is calculated many taimes after the priveous turn is complete
            //grab the vehicle widths and offsets
            double turnOffset = (mf.tool.width - mf.tool.overlap) * rowSkipsWidth + (isTurnLeft ? -mf.tool.offset * 2.0 : mf.tool.offset * 2.0);

            //orchard cross-track target: the real lateral distance to the next pass
            if (crossSwitchTrack != null && crossTurnOffset > 0.1) turnOffset = crossTurnOffset;

            //REQ 2026-12-02-2 (rule B): no not-worked pass inside the field on this side - nothing drawn, the turn waits
            if (NoPlanAutoTurn && !NoPlanTargetInField(Math.Abs(turnOffset))) return NoPlanNoTarget(rowSkipsWidth);

            pointSpacing = youTurnRadius * 0.1;

            //turn limit lines: per-field maneuver override (K primary / combined)
            if (youTurnPhase == 0) activeTurnStyle = ResolveTurnStyle(false);

            if (activeTurnStyle == 0)
            {
                //Albin turn
                if (turnOffset > UWideThreshold)
                {
                    return CreateCurveWideTurn();
                }

                //Ohmega turn
                else
                {
                    return CreateCurveOmegaTurn();
                }
            }
            else if (activeTurnStyle == 1)
            {
                return (KStyleTurnCurve());
            }

            //prgramming error if you got here
            return false;
        }

        public bool BuildABLineDubinsYouTurn()
        {
            //if mode is skip workedTracks -> mark current track as worked if sections were on, then find next
            //REQ 2026-12-02-2 (rule B): without a plan worked passes are never offered, whatever the skip mode
            if (skipMode == SkipMode.IgnoreWorkedTracks || NoPlanAutoTurn)
            {
                // Mark the current track as worked only if sections were actually on
                if (mf.trk.idx >= 0 && mf.trk.idx < mf.trk.gArr.Count)
                {
                    if (mf.autoBtnState == btnStates.Auto || mf.manualBtnState == btnStates.On)
                    {
                        mf.trk.gArr[mf.trk.idx].workedTracks.Add(mf.ABLine.howManyPathsAway);
                    }
                }

                //REQ 2026-12-02-3: without a plan around the HUD skip (S, S+1, S-1 ... 5 either way), not only further out
                if (NoPlanAutoTurn)
                {
                    int lane = NoPlanPickLane(true);
                    if (lane < 0) return NoPlanNoTarget(Properties.Settings.Default.set_youSkipWidth - 1);
                    rowSkipsWidth = lane;
                }
                else rowSkipsWidth = GetNextNotWorkedTrack(isTurnLeft, Properties.Settings.Default.set_youSkipWidth, true);
            }

            //NV follow plan: the plan picks the next row - skip UI/modes are ignored
            //while ON. The plan only ever targets a pass that exists inside the field,
            //so when nothing is left to do on this track we must NOT fall through to the
            //stock skip (it extrapolates onto a lane outside the boundary). Abort the
            //turn instead - the vehicle just runs out at the boundary.
            if (mf.plan.IsRuntimeOn)
            {
                //manual-flex pause: the wedge end is driven by hand - no automatic
                //turns until the driver picks up the dashed resume pass
                if (mf.plan.isFlexPause)
                {
                    ResetCreatedYouTurn();
                    return false;
                }

                if (mf.plan.TryNextTarget(mf.ABLine.howManyPathsAway, out int planTargetAB)
                    && mf.plan.IsTargetReachable(planTargetAB, youTurnRadius))
                {
                    int delta = planTargetAB - mf.ABLine.howManyPathsAway;
                    isTurnLeft = delta > 0 ? !mf.ABLine.isHeadingSameWay : mf.ABLine.isHeadingSameWay;
                    rowSkipsWidth = Math.Abs(delta);
                }
                else
                {
                    //no target left, or the wedge cut the next pass short of a turn
                    //anchor: hand the area to the driver when a manual resume pass
                    //exists, otherwise plain abort (vehicle runs out at the boundary)
                    //field 2026-07-16 diag: this abort loop is the suspect for "the
                    //first pass never counts down" - record which gate refused
                    if ((DateTime.UtcNow - lastPlanDiagLog).TotalSeconds > 15)
                    {
                        lastPlanDiagLog = DateTime.UtcNow;
                        bool hasT = mf.plan.TryNextTarget(mf.ABLine.howManyPathsAway, out int t);
                        Log.EventWriter("TurnPlan diag: AB turn abort at offset "
                            + mf.ABLine.howManyPathsAway
                            + (hasT ? ", target " + t + " NOT reachable" : ", NO target"));
                    }
                    mf.plan.TryEnterFlexPause();
                    ResetCreatedYouTurn();
                    return false;
                }
            }

            double turnOffset = (mf.tool.width - mf.tool.overlap) * rowSkipsWidth
                + (isTurnLeft ? -mf.tool.offset * 2.0 : mf.tool.offset * 2.0);

            //REQ 2026-12-02-2 (rule B): no not-worked pass inside the field on this side - nothing drawn, the turn waits
            if (NoPlanAutoTurn && !NoPlanTargetInField(Math.Abs(turnOffset))) return NoPlanNoTarget(rowSkipsWidth);

            pointSpacing = youTurnRadius * 0.1;

            //turn limit lines: per-field maneuver override (K primary / combined)
            if (youTurnPhase == 0) activeTurnStyle = ResolveTurnStyle(true);

            if (activeTurnStyle == 0)
            {

                //Wide turn
                if (turnOffset > UWideThreshold)
                {
                    return CreateABWideTurn();
                }
                //Small turn
                else
                {
                    return CreateABOmegaTurn();
                }
            }
            else if (activeTurnStyle == 1)
            {
                return KStyleTurnAB();
            }

            //prgramming error if you got here
            return false;
        }

        #region CreateTurn

        private bool CreateCurveOmegaTurn()
        {
            //keep from making turns constantly - wait 1.5 seconds
            if (mf.makeUTurnCounter < 4)
            {
                youTurnPhase = 0;
                return true;
            }

            if (mf.trk.idx < 0 || mf.trk.gArr.Count < mf.trk.idx) return true;
            CTrk track = mf.trk.gArr[mf.trk.idx];

            //grab the vehicle widths and offsets
            double turnOffset = (mf.tool.width - mf.tool.overlap) * rowSkipsWidth + (isTurnLeft ? -mf.tool.offset * 2.0 : mf.tool.offset * 2.0);

            switch (youTurnPhase)
            {
                case 0: //find the crossing points
                    if (!FindCurveTurnPoint(mf.curve, false))
                    {
                        if (track.mode == TrackMode.waterPivot || track.mode == TrackMode.bndCurve)
                        {
                            youTurnPhase = 11;//ignore
                        }
                        else
                            FailCreate();
                        return false;
                    }

                    //save a copy 
                    inClosestTurnPt = new CClose(closestTurnPt);

                    ytList?.Clear();

                    int count = mf.curve.isHeadingSameWay ? -1 : 1;
                    int curveIndex = inClosestTurnPt.curveIndex;

                    isOutOfBounds = true;
                    int stopIfWayOut = 0;

                    double head = 0; //gives error since isnt updated

                    while (isOutOfBounds)
                    {
                        stopIfWayOut++;
                        isOutOfBounds = false;

                        //creates half a circle starting at the crossing point
                        ytList.Clear();

                        curveIndex += count;

                        vec3 currentPos = new vec3(mf.curve.curList[curveIndex]);

                        if (!mf.curve.isHeadingSameWay) currentPos.heading += Math.PI;
                        if (currentPos.heading >= glm.twoPI) currentPos.heading -= glm.twoPI;
                        head = currentPos.heading;

                        CDubins dubYouTurnPath = new CDubins();
                        CDubins.turningRadius = youTurnRadius;

                        //now we go the other way to turn round
                        double invertHead = currentPos.heading - Math.PI;
                        if (invertHead <= -Math.PI) invertHead += glm.twoPI;
                        if (invertHead >= Math.PI) invertHead -= glm.twoPI;

                        vec3 goal = new vec3();

                        //neat trick to not have to add pi/2
                        if (isTurnLeft)
                        {
                            goal.easting = mf.curve.curList[curveIndex - count].easting + (Math.Cos(-invertHead) * turnOffset);
                            goal.northing = mf.curve.curList[curveIndex - count].northing + (Math.Sin(-invertHead) * turnOffset);
                        }
                        else
                        {
                            goal.easting = mf.curve.curList[curveIndex - count].easting - (Math.Cos(-invertHead) * turnOffset);
                            goal.northing = mf.curve.curList[curveIndex - count].northing - (Math.Sin(-invertHead) * turnOffset);
                        }

                        goal.heading = invertHead;

                        //generate the turn points
                        ytList = dubYouTurnPath.GenerateDubins(currentPos, goal);
                        if (ytList.Count == 0)
                        {
                            FailCreate();
                            return false;
                        }

                        if (stopIfWayOut == 300 || curveIndex < 1 || curveIndex > (mf.curve.curList.Count - 2))
                        {
                            //for some reason it doesn't go inside boundary
                            FailCreate();
                            return false;
                        }

                        for (int i = 0; i < ytList.Count; i++)
                        {
                            if (!IsPointAllowedForTurn(ytList[i]))
                            {
                                isOutOfBounds = true;
                                break;
                            }
                        }
                    }
                    inClosestTurnPt.curveIndex = curveIndex;

                    //too many points from Dubins - so cut
                    double distance;
                    int cnt = ytList.Count;
                    for (int i = 1; i < cnt - 2; i++)
                    {
                        distance = glm.DistanceSquared(ytList[i], ytList[i + 1]);
                        if (distance < pointSpacing)
                        {
                            ytList.RemoveAt(i + 1);
                            i--;
                            cnt = ytList.Count;
                        }
                    }

                    //move the turn to exact at the turnline
                    ytList = MoveTurnInsideTurnLine(ytList, head, false, false);
                    if (ytList.Count == 0)
                    {
                        FailCreate();
                        return false;
                    }

                    youTurnPhase = 1;
                    break;

                case 1:
                    //build the next line to add sequencelines
                    double widthMinusOverlap = mf.tool.width - mf.tool.overlap;

                    double distAway = widthMinusOverlap * (mf.curve.howManyPathsAway + ((isTurnLeft ^ mf.curve.isHeadingSameWay) ? rowSkipsWidth : -rowSkipsWidth)) + (mf.curve.isHeadingSameWay ? mf.tool.offset : -mf.tool.offset) + track.nudgeDistance;

                    distAway += (0.5 * widthMinusOverlap);

                    //create the next line
                    nextCurve = mf.curve.BuildNewOffsetList(distAway, track);

                    //get the index of the last yt point
                    double dis = double.MaxValue;
                    if (nextCurve.Count > 1)
                    {
                        for (int i = 1; i < nextCurve.Count; i++)
                        {
                            double newdis = glm.Distance(nextCurve[i], ytList[ytList.Count - 1]);
                            if (newdis < dis)
                            {
                                dis = newdis;
                                if (mf.curve.isHeadingSameWay) outClosestTurnPt.curveIndex = i - 1;
                                else outClosestTurnPt.curveIndex = i;
                            }
                        }

                        if (outClosestTurnPt.curveIndex >= 0)
                        {
                            outClosestTurnPt.closePt = new vec3(nextCurve[outClosestTurnPt.curveIndex]);
                            inClosestTurnPt.closePt = new vec3(mf.curve.curList[inClosestTurnPt.curveIndex]);

                            if (!AddCurveSequenceLines()) return false;
                        }
                    }

                    //fill in the gaps
                    double distanc;

                    int cnt4 = ytList.Count;
                    for (int i = 1; i < cnt4 - 2; i++)
                    {
                        int j = i + 1;
                        if (j == cnt4 - 1) continue;
                        distanc = glm.DistanceSquared(ytList[i], ytList[j]);
                        if (distanc > 1)
                        {
                            vec3 pointB = new vec3((ytList[i].easting + ytList[j].easting) / 2.0,
                                (ytList[i].northing + ytList[j].northing) / 2.0, ytList[i].heading);

                            ytList.Insert(j, pointB);
                            cnt4 = ytList.Count;
                            i--;
                        }
                    }

                    //calculate the new points headings based on fore and aft of point - smoother turns
                    cnt4 = ytList.Count;
                    vec3[] arr = new vec3[cnt4];
                    cnt4 -= 2;
                    ytList.CopyTo(arr);
                    ytList.Clear();

                    for (int i = 2; i < cnt4; i++)
                    {
                        vec3 pt3 = new vec3(arr[i]);
                        pt3.heading = Math.Atan2(arr[i + 1].easting - arr[i - 1].easting,
                            arr[i + 1].northing - arr[i - 1].northing);
                        if (pt3.heading < 0) pt3.heading += glm.twoPI;
                        ytList.Add(pt3);
                    }

                    //check to close
                    if (glm.Distance(ytList[0], mf.pivotAxlePos) < 3)
                    {
                        FailCreate();
                        return false;
                    }

                    isOutOfBounds = false;
                    youTurnPhase = 10;
                    turnTooCloseTrigger = false;
                    isTurnCreationTooClose = false;
                    return true;
            }
            return true;
        }

        private bool CreateCurveWideTurn()
        {
            //keep from making turns constantly - wait 1.5 seconds
            if (mf.makeUTurnCounter < 4)
            {
                youTurnPhase = 0;
                return true;
            }

            if (mf.trk.idx < 0 || mf.trk.gArr.Count < mf.trk.idx) return true;
            CTrk track = mf.trk.gArr[mf.trk.idx];

            //we are doing a wide turn
            double head = 0;
            int count = mf.curve.isHeadingSameWay ? -1 : 1;
            switch (youTurnPhase)
            {
                case 0:
                    //Create first semicircle
                    if (!FindCurveTurnPoint(mf.curve, false))
                    {
                        if (track.mode == TrackMode.waterPivot || track.mode == TrackMode.bndCurve)
                        {
                            youTurnPhase = 11;//ignore
                        }
                        else
                            FailCreate();
                        return false;
                    }
                    inClosestTurnPt = new CClose(closestTurnPt);
                    startOfTurnPt = new CClose(inClosestTurnPt);

                    //NV rigid U (sandbox port): fixed construction replaces the phased build
                    if (mf.tnl.IsFeatureOn)
                    {
                        int rci = inClosestTurnPt.curveIndex;
                        if (rci < 0) rci = 0;
                        if (rci >= mf.curve.curList.Count) rci = mf.curve.curList.Count - 1;
                        vec3 rPos = new vec3(mf.curve.curList[rci]);
                        double rHead = rPos.heading;
                        if (!mf.curve.isHeadingSameWay) rHead += Math.PI;
                        if (rHead >= glm.twoPI) rHead -= glm.twoPI;
                        double rigidOffset = (mf.tool.width - mf.tool.overlap) * rowSkipsWidth
                            + (isTurnLeft ? -mf.tool.offset * 2.0 : mf.tool.offset * 2.0);
                        return BuildRigidUTurn(rPos, rHead, rigidOffset);
                    }

                    int stopIfWayOut = 0;
                    isOutOfBounds = true;

                    while (isOutOfBounds)
                    {
                        isOutOfBounds = false;
                        stopIfWayOut++;

                        vec3 currentPos = new vec3(mf.curve.curList[inClosestTurnPt.curveIndex]);

                        head = currentPos.heading;
                        if (!mf.curve.isHeadingSameWay) head += Math.PI;
                        if (head > glm.twoPI) head -= glm.twoPI;
                        currentPos.heading = head;

                        // creates half a circle starting at the crossing point
                        ytList.Clear();
                        ytList.Add(currentPos);

                        //Taken from Dubbins
                        while (Math.Abs(head - currentPos.heading) < Math.PI)
                        {
                            //Update the position of the car
                            currentPos.easting += pointSpacing * Math.Sin(currentPos.heading);
                            currentPos.northing += pointSpacing * Math.Cos(currentPos.heading);

                            //Which way are we turning?
                            double turnParameter = isTurnLeft ? -1.0 : 1.0;

                            //Update the heading (U exit radius when turn limit lines on)
                            currentPos.heading += (pointSpacing / (mf.tnl.IsFeatureOn ? UOutRadius : youTurnRadius)) * turnParameter;

                            //Add the new coordinate to the path
                            ytList.Add(currentPos);
                        }

                        int cnt4 = ytList.Count;
                        if (cnt4 == 0)
                        {
                            FailCreate();
                            return false;
                        }

                        //Are we out of bounds?
                        for (int j = 0; j < cnt4; j += 2)
                        {
                            if (!IsPointAllowedForTurn(ytList[j]))
                            {
                                isOutOfBounds = true;
                                break;
                            }
                        }

                        //first check if not out of bounds, add a bit more to clear turn line, set to phase 2
                        if (!isOutOfBounds)
                        {
                            ytList = MoveTurnInsideTurnLine(ytList, head, true, false);
                            if (ytList.Count == 0)
                            {
                                FailCreate();
                                return false;
                            }
                            youTurnPhase = 1;
                            return true;
                        }

                        if (stopIfWayOut == 300 || inClosestTurnPt.curveIndex < 1 || inClosestTurnPt.curveIndex > (mf.curve.curList.Count - 2))
                        {
                            //for some reason it doesn't go inside boundary
                            FailCreate();
                            return false;
                        }

                        //keep moving infield till pattern is all inside
                        inClosestTurnPt.curveIndex = inClosestTurnPt.curveIndex + count;
                        inClosestTurnPt.closePt = new vec3(mf.curve.curList[inClosestTurnPt.curveIndex]);


                        //set the flag to Critical stop machine
                        if (glm.Distance(ytList[0], mf.pivotAxlePos) < 3)
                        {
                            FailCreate();
                            return false;
                        }
                    }

                    return false;

                case 1:
                    //build the next line to add sequencelines
                    double widthMinusOverlap = mf.tool.width - mf.tool.overlap;

                    double distAway = widthMinusOverlap * (mf.curve.howManyPathsAway + ((isTurnLeft ^ mf.curve.isHeadingSameWay) ? rowSkipsWidth : -rowSkipsWidth)) + (mf.curve.isHeadingSameWay ? mf.tool.offset : -mf.tool.offset) + track.nudgeDistance;

                    distAway += (0.5 * widthMinusOverlap);

                    //create the next line
                    nextCurve = mf.curve.BuildNewOffsetList(distAway, track);

                    //going with or against boundary?
                    bool isTurnLineSameWay = true;
                    double headingDifference = Math.Abs(inClosestTurnPt.turnLineHeading - ytList[ytList.Count - 1].heading);
                    if (headingDifference > glm.PIBy2 && headingDifference < 3 * glm.PIBy2) isTurnLineSameWay = false;

                    if (!FindCurveOutTurnPoint(mf.curve, ref nextCurve, startOfTurnPt, isTurnLineSameWay))
                    {
                        //error
                        FailCreate();
                        return false;
                    }
                    outClosestTurnPt = new CClose(closestTurnPt);

                    //move the turn inside of turnline with help from the crossingCurvePoints
                    isOutOfBounds = true;
                    while (isOutOfBounds)
                    {
                        isOutOfBounds = false;
                        vec3 currentPos = new vec3(nextCurve[outClosestTurnPt.curveIndex]);

                        head = currentPos.heading;
                        if ((!mf.curve.isHeadingSameWay && !isOutSameCurve) || (mf.curve.isHeadingSameWay && isOutSameCurve)) head += Math.PI;
                        if (head > glm.twoPI) head -= glm.twoPI;
                        currentPos.heading = head;

                        // creates half a circle starting at the crossing point
                        ytList2?.Clear();
                        ytList2.Add(currentPos);

                        //Taken from Dubbins
                        while (Math.Abs(head - currentPos.heading) < Math.PI)
                        {
                            //Update the position of the car
                            currentPos.easting += pointSpacing * Math.Sin(currentPos.heading);
                            currentPos.northing += pointSpacing * Math.Cos(currentPos.heading);

                            //Which way are we turning?
                            double turnParameter = isTurnLeft ? 1.0 : -1.0;

                            //Update the heading (U entry radius when turn limit lines on)
                            currentPos.heading += (pointSpacing / (mf.tnl.IsFeatureOn ? UInRadius : youTurnRadius)) * turnParameter;

                            //Add the new coordinate to the path
                            ytList2.Add(currentPos);
                        }

                        int cnt3 = ytList2.Count;
                        if (cnt3 == 0)
                        {
                            FailCreate();
                            return false;
                        }

                        //Are we out of bounds?
                        for (int j = 0; j < cnt3; j += 2)
                        {
                            if (!IsPointAllowedForTurn(ytList2[j]))
                            {
                                isOutOfBounds = true;
                                break;
                            }
                        }

                        //first check if not out of bounds, add a bit more to clear turn line, set to phase 2
                        if (!isOutOfBounds)
                        {
                            ytList2 = MoveTurnInsideTurnLine(ytList2, head, true, true);
                            if (ytList2.Count == 0)
                            {
                                FailCreate();
                                return false;
                            }
                            youTurnPhase = 2;
                            return true;
                        }

                        if (outClosestTurnPt.curveIndex < 1 || outClosestTurnPt.curveIndex > (nextCurve.Count - 2))
                        {
                            //for some reason it doesn't go inside boundary
                            FailCreate();
                            return false;
                        }

                        //keep moving infield till pattern is all inside
                        if (!isOutSameCurve) outClosestTurnPt.curveIndex = outClosestTurnPt.curveIndex + count;
                        else outClosestTurnPt.curveIndex = outClosestTurnPt.curveIndex - count;
                        outClosestTurnPt.closePt = new vec3(nextCurve[outClosestTurnPt.curveIndex]);

                    }
                    return false;

                case 2:
                    //Bind the two turns together
                    int cnt1 = ytList.Count;
                    int cnt2 = ytList2.Count;

                    //Validate that both lists have elements to prevent crashes
                    if (cnt1 == 0 || cnt2 == 0)
                    {
                        FailCreate();
                        return false;
                    }

                    //Find if the turn goes same way as turnline heading
                    bool isFirstTurnLineSameWay = true;
                    double firstHeadingDifference = Math.Abs(inClosestTurnPt.turnLineHeading - ytList[ytList.Count - 1].heading);
                    if (firstHeadingDifference > glm.PIBy2 && firstHeadingDifference < 3 * glm.PIBy2) isFirstTurnLineSameWay = false;

                    //finds out start and goal point along the tunline
                    FindInnerTurnPoints(ytList[cnt1 - 1], ytList[0].heading, inClosestTurnPt, isFirstTurnLineSameWay);
                    CClose startClosestTurnPt = new CClose(closestTurnPt);

                    FindInnerTurnPoints(ytList2[cnt2 - 1], ytList2[0].heading + Math.PI, outClosestTurnPt, !isFirstTurnLineSameWay);
                    CClose goalClosestTurnPt = new CClose(closestTurnPt);

                    //we have 2 different turnLine crossings
                    if (startClosestTurnPt.turnLineNum != goalClosestTurnPt.turnLineNum)
                    {
                        FailCreate();
                        return false;
                    }

                    //segment index is the "A" of the segment. segmentIndex+1 would be the "B"
                    //is in and out on same segment? so only 1 segment
                    if (startClosestTurnPt.turnLineIndex == goalClosestTurnPt.turnLineIndex)
                    {
                        for (int a = 0; a < cnt2; a++)
                        {
                            ytList.Add(new vec3(ytList2[cnt2 - 1 - a]));
                        }
                    }
                    else
                    {
                        //mulitple segments
                        vec3 tPoint = new vec3();
                        int turnCount = mf.bnd.bndList[startClosestTurnPt.turnLineNum].turnLine.Count;

                        //how many points from turnline do we add
                        int loops = Math.Abs(startClosestTurnPt.turnLineIndex - goalClosestTurnPt.turnLineIndex);

                        //are we crossing a border?
                        if (loops > (mf.bnd.bndList[startClosestTurnPt.turnLineNum].turnLine.Count / 2))
                        {
                            if (startClosestTurnPt.turnLineIndex < goalClosestTurnPt.turnLineIndex)
                            {
                                loops = (turnCount - goalClosestTurnPt.turnLineIndex) + startClosestTurnPt.turnLineIndex;
                            }
                            else
                            {
                                loops = (turnCount - startClosestTurnPt.turnLineIndex) + goalClosestTurnPt.turnLineIndex;
                            }
                        }

                        //countExit up - start with B which is next A
                        if (isFirstTurnLineSameWay)
                        {
                            for (int i = 0; i < loops; i++)
                            {
                                if ((startClosestTurnPt.turnLineIndex + 1) >= turnCount) startClosestTurnPt.turnLineIndex = -1;

                                tPoint = mf.bnd.bndList[startClosestTurnPt.turnLineNum].turnLine[startClosestTurnPt.turnLineIndex + 1];
                                startClosestTurnPt.turnLineIndex++;
                                if (startClosestTurnPt.turnLineIndex >= turnCount)
                                    startClosestTurnPt.turnLineIndex = 0;
                                ytList.Add(tPoint);
                            }
                        }
                        else //countExit down = start with A
                        {
                            for (int i = 0; i < loops; i++)
                            {
                                tPoint = mf.bnd.bndList[startClosestTurnPt.turnLineNum].turnLine[startClosestTurnPt.turnLineIndex];
                                startClosestTurnPt.turnLineIndex--;
                                if (startClosestTurnPt.turnLineIndex == -1)
                                    startClosestTurnPt.turnLineIndex = turnCount - 1;
                                ytList.Add(tPoint);
                            }
                        }

                        //add the out from ytList2
                        for (int a = 0; a < cnt2; a++)
                        {
                            ytList.Add(new vec3(ytList2[cnt2 - 1 - a]));
                        }
                    }

                    if (!AddCurveSequenceLines()) return false;

                    //fill in the gaps
                    double distance;

                    int cnt = ytList.Count;
                    for (int i = 1; i < cnt - 2; i++)
                    {
                        int j = i + 1;
                        if (j == cnt - 1) continue;
                        distance = glm.DistanceSquared(ytList[i], ytList[j]);
                        if (distance > 1)
                        {
                            vec3 pointB = new vec3((ytList[i].easting + ytList[j].easting) / 2.0,
                                (ytList[i].northing + ytList[j].northing) / 2.0, ytList[i].heading);

                            ytList.Insert(j, pointB);
                            cnt = ytList.Count;
                            i--;
                        }
                    }

                    //calculate the new points headings based on fore and aft of point - smoother turns
                    cnt = ytList.Count;
                    vec3[] arr = new vec3[cnt];
                    cnt -= 2;
                    ytList.CopyTo(arr);
                    ytList.Clear();

                    for (int i = 2; i < cnt; i++)
                    {
                        vec3 pt3 = new vec3(arr[i]);
                        pt3.heading = Math.Atan2(arr[i + 1].easting - arr[i - 1].easting,
                            arr[i + 1].northing - arr[i - 1].northing);
                        if (pt3.heading < 0) pt3.heading += glm.twoPI;
                        ytList.Add(pt3);
                    }

                    //check to close
                    if (glm.Distance(ytList[0], mf.pivotAxlePos) < 3)
                    {
                        FailCreate();
                        return false;
                    }

                    //are we continuing the same way?
                    isGoingStraightThrough = Math.PI - Math.Abs(Math.Abs(ytList[ytList.Count - 2].heading - ytList[1].heading) - Math.PI) < glm.PIBy2;
                    ytList2?.Clear();
                    isOutOfBounds = false;
                    youTurnPhase = 10;
                    turnTooCloseTrigger = false;
                    isTurnCreationTooClose = false;
                    return true;
            }

            // just in case
            return false;
        }

        private bool CreateABOmegaTurn()
        {
            //keep from making turns constantly - wait 1.5 seconds
            if (mf.makeUTurnCounter < 4)
            {
                youTurnPhase = 0;
                return true;
            }

            double head = mf.ABLine.abHeading;
            if (!mf.ABLine.isHeadingSameWay) head += Math.PI;
            if (head >= glm.twoPI) head -= glm.twoPI;

            //we are doing an omega turn
            switch (youTurnPhase)
            {
                case 0:
                    //how far are we from any turn boundary
                    FindABTurnPoint(new vec3(mf.ABLine.rEastAB, mf.ABLine.rNorthAB, head));

                    //or did we lose the turnLine - we are on the highway cuz we left the outer/inner turn boundary
                    if (closestTurnPt.turnLineIndex != -1)
                    {
                        //calculate the distance to the turnline
                        mf.distancePivotToTurnLine = glm.Distance(mf.pivotAxlePos, closestTurnPt.closePt);
                    }
                    else
                    {
                        //Full emergency stop code goes here, it thinks its auto turn, but its not!
                        FailCreate();
                        return false;
                    }
                    inClosestTurnPt = new CClose(closestTurnPt);

                    CDubins dubYouTurnPath = new CDubins();
                    CDubins.turningRadius = youTurnRadius;

                    //grab the vehicle widths and offsets
                    double turnOffset = (mf.tool.width - mf.tool.overlap) * rowSkipsWidth + (isTurnLeft ? -mf.tool.offset * 2.0 : mf.tool.offset * 2.0);

                    vec3 start = new vec3(inClosestTurnPt.closePt);
                    start.heading = head;

                    vec3 goal = new vec3(start);

                    //now we go the other way to turn round
                    double invertedHead = head - Math.PI;
                    if (invertedHead < 0) invertedHead += glm.twoPI;
                    if (invertedHead > glm.twoPI) invertedHead -= glm.twoPI;

                    if (isTurnLeft)
                    {
                        goal.easting = goal.easting + (Math.Cos(-invertedHead) * turnOffset);
                        goal.northing = goal.northing + (Math.Sin(-invertedHead) * turnOffset);
                    }
                    else
                    {
                        goal.easting = goal.easting - (Math.Cos(-invertedHead) * turnOffset);
                        goal.northing = goal.northing - (Math.Sin(-invertedHead) * turnOffset);
                    }

                    goal.heading = invertedHead;

                    //generate the turn points
                    ytList = dubYouTurnPath.GenerateDubins(start, goal);
                    isOutOfBounds = true;

                    if (ytList.Count == 0)
                    {
                        FailCreate();
                        return false;
                    }

                    youTurnPhase = 1;

                    double distance;

                    int cnt = ytList.Count;
                    for (int i = 1; i < cnt - 2; i++)
                    {
                        distance = glm.DistanceSquared(ytList[i], ytList[i + 1]);
                        if (distance < pointSpacing)
                        {
                            ytList.RemoveAt(i + 1);
                            i--;
                            cnt = ytList.Count;
                        }
                    }

                    return true;

                case 1:
                    //move out
                    ytList = MoveTurnInsideTurnLine(ytList, head, false, false);

                    if (ytList.Count == 0)
                    {
                        FailCreate();
                        return false;
                    }

                    isOutOfBounds = false;
                    youTurnPhase = 10;
                    turnTooCloseTrigger = false;
                    isTurnCreationTooClose = false;

                    if (!AddABSequenceLines()) return false;

                    return true;
            }

            return true;

        }

        private bool CreateABWideTurn()
        {
            //keep from making turns constantly - wait 1.5 seconds
            if (mf.makeUTurnCounter < 4)
            {
                youTurnPhase = 0;
                return true;
            }

            double head = mf.ABLine.abHeading;
            if (!mf.ABLine.isHeadingSameWay) head += Math.PI;
            if (head >= glm.twoPI) head -= glm.twoPI;


            //NV rigid U (sandbox port): fixed construction replaces the phased stock build
            if (mf.tnl.IsFeatureOn)
            {
                double rigidOffset = (mf.tool.width - mf.tool.overlap) * rowSkipsWidth
                    + (isTurnLeft ? -mf.tool.offset * 2.0 : mf.tool.offset * 2.0);
                return BuildRigidUTurn(new vec3(mf.ABLine.rEastAB, mf.ABLine.rNorthAB, head), head, rigidOffset);
            }

            //step 1 turn in to the turnline
            switch (youTurnPhase)
            {
                case 0:
                    //grab the pure pursuit point right on ABLine
                    vec3 onPurePoint = new vec3(mf.ABLine.rEastAB, mf.ABLine.rNorthAB, 0);

                    //how far are we from any turn boundary
                    FindABTurnPoint(onPurePoint);

                    //save a copy for first point
                    inClosestTurnPt = new CClose(closestTurnPt);
                    startOfTurnPt = new CClose(closestTurnPt);

                    //already no turnline
                    if (inClosestTurnPt.turnLineIndex == -1)
                    {
                        FailCreate();
                        return false;
                    }

                    //creates half a circle starting at the crossing point
                    ytList?.Clear();
                    vec3 currentPos = new vec3(inClosestTurnPt.closePt.easting, inClosestTurnPt.closePt.northing, head);
                    ytList.Add(currentPos);

                    //Taken from Dubbins
                    while (Math.Abs(head - currentPos.heading) < Math.PI)
                    {
                        //Update the position of the car
                        currentPos.easting += pointSpacing * Math.Sin(currentPos.heading);
                        currentPos.northing += pointSpacing * Math.Cos(currentPos.heading);

                        //Which way are we turning?
                        double turnParameter = isTurnLeft ? -1.0 : 1.0;

                        //Update the heading (U exit radius when turn limit lines on)
                        currentPos.heading += (pointSpacing / (mf.tnl.IsFeatureOn ? UOutRadius : youTurnRadius)) * turnParameter;

                        //Add the new coordinate to the path
                        ytList.Add(currentPos);
                    }

                    //move the half circle to tangent the turnline
                    isOutOfBounds = true;
                    ytList = MoveTurnInsideTurnLine(ytList, head, true, false);

                    //if it couldn't be done this will trigger
                    if (ytList.Count == 0)
                    {
                        FailCreate();
                        return false;
                    }

                    mf.distancePivotToTurnLine = glm.Distance(ytList[0], mf.pivotAxlePos);

                    youTurnPhase = 1;
                    return true;

                case 1:
                    //build the next line to add sequencelines
                    double widthMinusOverlap = mf.tool.width - mf.tool.overlap;

                    CTrk track = mf.trk.gArr[mf.trk.idx];

                    double distAway = widthMinusOverlap * (mf.ABLine.howManyPathsAway + ((isTurnLeft ^ mf.ABLine.isHeadingSameWay) ? rowSkipsWidth : -rowSkipsWidth)) + (mf.ABLine.isHeadingSameWay ? mf.tool.offset : -mf.tool.offset) + track.nudgeDistance;

                    distAway += (0.5 * widthMinusOverlap);

                    //NV custom U overshoot: aim the entry arc at a virtual line pushed outward by
                    //"overshoot distance", so a large entry radius overshoots and a short reverse
                    //(driver) then aligns onto the real row. 0 = tangent the real line (stock).
                    //Negative = aim inside the line (REQ 2026-10-17-1), the same offset flipped.
                    if (mf.tnl.IsFeatureOn)
                    {
                        double over = UOffsetForSide(isTurnLeft);
                        if (Math.Abs(over) > 0.01)
                            distAway += ((isTurnLeft ^ mf.ABLine.isHeadingSameWay) ? over : -over);
                    }

                    nextCurve = mf.curve.BuildNewOffsetList(distAway, track);

                    //going with or against boundary?
                    bool isTurnLineSameWay = true;
                    double headingDifference = Math.Abs(startOfTurnPt.closePt.heading - ytList[ytList.Count - 1].heading);
                    if (headingDifference > glm.PIBy2 && headingDifference < 3 * glm.PIBy2) isTurnLineSameWay = false;

                    if (!FindABOutTurnPoint(mf.ABLine, ref nextCurve, inClosestTurnPt, isTurnLineSameWay))
                    {
                        //error
                        FailCreate();
                        return false;
                    }
                    outClosestTurnPt = new CClose(closestTurnPt);

                    vec3 pointPos = new vec3(outClosestTurnPt.closePt.easting, outClosestTurnPt.closePt.northing, 0);
                    double headie;
                    if (!isOutSameCurve)
                    {
                        headie = head;
                    }
                    else
                    {
                        headie = head + Math.PI;
                        if (headie >= glm.twoPI) headie -= glm.twoPI;
                    }
                    pointPos.heading = headie;

                    //step 3 create half cirkle in new list
                    ytList2?.Clear();
                    ytList2.Add(pointPos);

                    //Taken from Dubbins
                    while (Math.Abs(headie - pointPos.heading) < Math.PI)
                    {
                        //Update the position of the car
                        pointPos.easting += pointSpacing * Math.Sin(pointPos.heading);
                        pointPos.northing += pointSpacing * Math.Cos(pointPos.heading);

                        //Which way are we turning?
                        double turnParameter = isTurnLeft ? 1.0 : -1.0;

                        //Update the heading (U entry radius when turn limit lines on)
                        pointPos.heading += (pointSpacing / (mf.tnl.IsFeatureOn ? UInRadius : youTurnRadius)) * turnParameter;

                        //Add the new coordinate to the path
                        ytList2.Add(pointPos);
                    }

                    //move the half circle to tangent the turnline
                    isOutOfBounds = true;
                    ytList2 = MoveTurnInsideTurnLine(ytList2, headie, true, true);

                    if (ytList2.Count == 0)
                    {
                        FailCreate();
                        return false;
                    }

                    youTurnPhase = 2;
                    return true;

                case 2:
                    int cnt1 = ytList.Count;
                    int cnt2 = ytList2.Count;

                    //Validate that both lists have elements to prevent crashes
                    if (cnt1 == 0 || cnt2 == 0)
                    {
                        FailCreate();
                        return false;
                    }

                    //Find if the turn goes same way as turnline heading
                    bool isFirstTurnLineSameWay = true;
                    double firstHeadingDifference = Math.Abs(inClosestTurnPt.turnLineHeading - ytList[ytList.Count - 1].heading);

                    if (firstHeadingDifference > glm.PIBy2 && firstHeadingDifference < 3 * glm.PIBy2) isFirstTurnLineSameWay = false;

                    //finds out start and goal point along the tunline
                    FindInnerTurnPoints(ytList[cnt1 - 1], ytList[0].heading, inClosestTurnPt, isFirstTurnLineSameWay);
                    CClose startClosestTurnPt = new CClose(closestTurnPt);

                    FindInnerTurnPoints(ytList2[cnt2 - 1], ytList2[0].heading + Math.PI, outClosestTurnPt, !isFirstTurnLineSameWay);
                    CClose goalClosestTurnPt = new CClose(closestTurnPt);

                    //we have 2 different turnLine crossings
                    if (startClosestTurnPt.turnLineNum != goalClosestTurnPt.turnLineNum)
                    {
                        FailCreate();
                        return false;
                    }

                    //segment index is the "A" of the segment. segmentIndex+1 would be the "B"
                    //is in and out on same segment? so only 1 segment
                    if (startClosestTurnPt.turnLineIndex == goalClosestTurnPt.turnLineIndex)
                    {
                        for (int a = 0; a < cnt2; a++)
                        {
                            ytList.Add(new vec3(ytList2[cnt2 - 1 - a]));
                        }

                    }
                    else
                    {
                        //multiple segments
                        vec3 tPoint = new vec3();
                        int turnCount = mf.bnd.bndList[startClosestTurnPt.turnLineNum].turnLine.Count;

                        //how many points from turnline do we add
                        int loops = Math.Abs(startClosestTurnPt.turnLineIndex - goalClosestTurnPt.turnLineIndex);

                        //TODO: Generates error if trying to go around more than half of something...... Do we ever?
                        //are we crossing a border?
                        if (loops > (mf.bnd.bndList[startClosestTurnPt.turnLineNum].turnLine.Count / 2))
                        {
                            if (startClosestTurnPt.turnLineIndex < goalClosestTurnPt.turnLineIndex)
                            {
                                loops = (turnCount - goalClosestTurnPt.turnLineIndex) + startClosestTurnPt.turnLineIndex;
                            }
                            else
                            {
                                loops = (turnCount - startClosestTurnPt.turnLineIndex) + goalClosestTurnPt.turnLineIndex;
                            }
                        }

                        //countExit up - start with B which is next A
                        if (isFirstTurnLineSameWay)
                        {
                            for (int i = 0; i < loops; i++)
                            {
                                if ((startClosestTurnPt.turnLineIndex + 1) >= turnCount) startClosestTurnPt.turnLineIndex = -1;

                                tPoint = mf.bnd.bndList[startClosestTurnPt.turnLineNum].turnLine[startClosestTurnPt.turnLineIndex + 1];
                                startClosestTurnPt.turnLineIndex++;
                                if (startClosestTurnPt.turnLineIndex >= turnCount)
                                    startClosestTurnPt.turnLineIndex = 0;
                                ytList.Add(tPoint);
                            }
                        }
                        else //countExit down = start with A
                        {
                            for (int i = 0; i < loops; i++)
                            {
                                tPoint = mf.bnd.bndList[startClosestTurnPt.turnLineNum].turnLine[startClosestTurnPt.turnLineIndex];
                                startClosestTurnPt.turnLineIndex--;
                                if (startClosestTurnPt.turnLineIndex == -1)
                                    startClosestTurnPt.turnLineIndex = turnCount - 1;
                                ytList.Add(tPoint);
                            }
                        }

                        //add the out from ytList2
                        for (int a = 0; a < cnt2; a++)
                        {
                            ytList.Add(new vec3(ytList2[cnt2 - 1 - a]));
                        }
                    }

                    //fill in the gaps
                    double distance;

                    int cnt = ytList.Count;
                    for (int i = 1; i < cnt - 2; i++)
                    {
                        int j = i + 1;
                        if (j == cnt - 1) continue;
                        distance = glm.DistanceSquared(ytList[i], ytList[j]);
                        if (distance > 1)
                        {
                            vec3 pointB = new vec3((ytList[i].easting + ytList[j].easting) / 2.0,
                                (ytList[i].northing + ytList[j].northing) / 2.0, ytList[i].heading);

                            ytList.Insert(j, pointB);
                            cnt = ytList.Count;
                            i--;
                        }
                    }

                    //calculate the new points headings based on fore and aft of point - smoother turns
                    cnt = ytList.Count;
                    vec3[] arr = new vec3[cnt];
                    cnt -= 2;
                    ytList.CopyTo(arr);
                    ytList.Clear();

                    for (int i = 2; i < cnt; i++)
                    {
                        vec3 pt3 = new vec3(arr[i]);
                        pt3.heading = Math.Atan2(arr[i + 1].easting - arr[i - 1].easting,
                            arr[i + 1].northing - arr[i - 1].northing);
                        if (pt3.heading < 0) pt3.heading += glm.twoPI;
                        ytList.Add(pt3);
                    }

                    //AddABSequenceLines
                    //check to close
                    if (glm.Distance(ytList[0], mf.pivotAxlePos) < 3)
                    {
                        FailCreate();
                        return false;
                    }

                    //are we continuing the same way?
                    isGoingStraightThrough = Math.PI - Math.Abs(Math.Abs(ytList[ytList.Count - 2].heading - ytList[1].heading) - Math.PI) < glm.PIBy2;

                    isOutOfBounds = false;
                    youTurnPhase = 10;
                    turnTooCloseTrigger = false;
                    isTurnCreationTooClose = false;
                    ytList2?.Clear();

                    if (!AddABSequenceLines()) return false;

                    return true;
            }

            //just in case
            return false;
        }

        #endregion


        #region KStyle turns
        public bool KStyleTurnCurve()
        {
            //grab the vehicle widths and offsets
            double turnOffset = (mf.tool.width - mf.tool.overlap) * rowSkipsWidth + (isTurnLeft ? -mf.tool.offset * 2.0 : mf.tool.offset * 2.0);
            double pointSpacing = youTurnRadius * 0.1;

            isHeadingSameWay = mf.curve.isHeadingSameWay;

            int turnIndex = mf.bnd.IsPointInsideTurnArea(mf.pivotAxlePos);
            if (mf.makeUTurnCounter < 4 || turnIndex != 0)
            {
                youTurnPhase = 0;
                return true;
            }

            mf.makeUTurnCounter = 0;

            if (!FindCurveTurnPoint(mf.curve, true))
            {
                FailCreate();
                return false;
            }

            //save a copy
            inClosestTurnPt = new CClose(closestTurnPt);

            ytList?.Clear();

            //NV rigid K (sandbox port): fixed construction, handles the tight case with a
            //split + guided reverse leg - replaces the old parallel-then-enter shape
            if (mf.tnl.IsFeatureOn)
            {
                int ci = inClosestTurnPt.curveIndex;
                if (ci < 0) ci = 0;
                if (ci >= mf.curve.curList.Count) ci = mf.curve.curList.Count - 1;
                double kHead = mf.curve.curList[ci].heading;
                if (!isHeadingSameWay) kHead += Math.PI;
                if (kHead >= glm.twoPI) kHead -= glm.twoPI;
                return BuildRigidKTurn(inClosestTurnPt.closePt, kHead, turnOffset);
            }

            int count = isHeadingSameWay ? -1 : 1;
            int curveIndex = inClosestTurnPt.curveIndex + count;

            bool pointOutOfBnd = true;
            int stopIfWayOut = 0;

            double head = 0;

            while (pointOutOfBnd)
            {
                stopIfWayOut++;
                pointOutOfBnd = false;

                //creates half a circle starting at the crossing point
                ytList.Clear();
                if (curveIndex >= mf.curve.curList.Count || curveIndex < 0)
                {
                    FailCreate();
                    return false;
                }
                vec3 currentPos = new vec3(mf.curve.curList[curveIndex]);

                curveIndex += count;

                if (!isHeadingSameWay) currentPos.heading += Math.PI;
                if (currentPos.heading >= glm.twoPI) currentPos.heading -= glm.twoPI;

                ytList.Add(currentPos);

                while (Math.Abs(ytList[0].heading - currentPos.heading) < 2.2)
                {
                    //Update the position of the car
                    currentPos.easting += pointSpacing * Math.Sin(currentPos.heading);
                    currentPos.northing += pointSpacing * Math.Cos(currentPos.heading);

                    //Which way are we turning?
                    double turnParameter = isTurnLeft ? -1.0 : 1.0;

                    //Update the heading (K exit radius when turn limit lines on)
                    currentPos.heading += (pointSpacing / (mf.tnl.IsFeatureOn ? KExitRadius : youTurnRadius)) * turnParameter;

                    //Add the new coordinate to the path
                    ytList.Add(currentPos);
                }

                for (int i = 0; i < ytList.Count; i++)
                {
                    if (!IsPointAllowedForTurn(ytList[i]))
                    {
                        pointOutOfBnd = true;
                        break;
                    }
                }
            }

            //move out
            head = ytList[0].heading;
            double cosHead = Math.Cos(head) * 0.1;
            double sinHead = Math.Sin(head) * 0.1;
            vec3[] arr2 = new vec3[ytList.Count];
            ytList.CopyTo(arr2);
            ytList.Clear();

            //step 2 move the turn inside with steps of 0.1 meter
            int j = 0;
            pointOutOfBnd = false;

            while (!pointOutOfBnd)
            {
                stopIfWayOut++;
                pointOutOfBnd = false;
                mf.distancePivotToTurnLine = glm.DistanceSquared(arr2[0], mf.pivotAxlePos);

                for (int i = 0; i < arr2.Length; i++)
                {
                    arr2[i].easting += (sinHead);
                    arr2[i].northing += (cosHead);
                }

                for (j = 0; j < arr2.Length; j++)
                {
                    if (!IsPointAllowedForTurn(arr2[j]))
                    {
                        pointOutOfBnd = true;
                        break;
                    }
                }

                if (stopIfWayOut == 300 || (mf.distancePivotToTurnLine < 6))
                {
                    //for some reason it doesn't go inside boundary, return empty list
                    return false;
                }
            }

            ytList.AddRange(arr2);

            //add start extension from curve points
            curveIndex -= count;

            //point used to set next guidance line

            //now we go the other way to turn round
            head = ytList[0].heading;
            head -= Math.PI;
            if (head < -Math.PI) head += glm.twoPI;
            if (head > Math.PI) head -= glm.twoPI;

            if (head >= glm.twoPI) head -= glm.twoPI;
            else if (head < 0) head += glm.twoPI;

            //add the tail to first turn
            head = ytList[ytList.Count - 1].heading;

            vec3 pt;
            for (int i = 1; i <= (int)(3 * turnOffset); i++)
            {
                pt.easting = ytList[ytList.Count - 1].easting + (Math.Sin(head) * 0.5);
                pt.northing = ytList[ytList.Count - 1].northing + (Math.Cos(head) * 0.5);
                pt.heading = 0;
                ytList.Add(pt);
            }

            //leading in line of turn
            for (int i = 0; i < 4; i++)
            {
                ytList.Insert(0, new vec3(mf.curve.curList[curveIndex + i * count]));
            }

            //fill in the gaps
            double distance;

            int cnt = ytList.Count;
            for (int i = 1; i < cnt - 2; i++)
            {
                j = i + 1;
                if (j == cnt - 1) continue;
                distance = glm.DistanceSquared(ytList[i], ytList[j]);
                if (distance > 1)
                {
                    vec3 pointB = new vec3((ytList[i].easting + ytList[j].easting) / 2.0,
                        (ytList[i].northing + ytList[j].northing) / 2.0, ytList[i].heading);

                    ytList.Insert(j, pointB);
                    cnt = ytList.Count;
                    i--;
                }
            }

            //calculate line headings
            vec3[] arr = new vec3[ytList.Count];
            ytList.CopyTo(arr);
            ytList.Clear();

            for (int i = 0; i < arr.Length - 1; i++)
            {
                arr[i].heading = Math.Atan2(arr[i + 1].easting - arr[i].easting, arr[i + 1].northing - arr[i].northing);
                if (arr[i].heading < 0) arr[i].heading += glm.twoPI;
                ytList.Add(arr[i]);
            }

            mf.distancePivotToTurnLine = glm.Distance(ytList[0], mf.pivotAxlePos);

            isOutOfBounds = false;
            youTurnPhase = 10;
            turnTooCloseTrigger = false;
            isTurnCreationTooClose = false;

            return true;
        }

        public bool KStyleTurnAB()
        {
            double pointSpacing = youTurnRadius * 0.1;

            int turnIndex = mf.bnd.IsPointInsideTurnArea(mf.pivotAxlePos);
            if (mf.makeUTurnCounter < 4 || turnIndex != 0)
            {
                youTurnPhase = 0;
                return true;
            }

            mf.makeUTurnCounter = 0;

            //step 1 turn in to the turnline
            if (youTurnPhase == 0)
            {
                isOutOfBounds = true;


                //timer.Start();
                //grab the pure pursuit point right on ABLine
                vec3 onPurePoint = new vec3(mf.ABLine.rEastAB, mf.ABLine.rNorthAB, 0);

                //how far are we from any turn boundary
                FindClosestTurnPoint(onPurePoint);

                //save a copy for first point
                inClosestTurnPt = new CClose(closestTurnPt);

                //already no turnline
                if (inClosestTurnPt.turnLineIndex == -1) return false;

                //calculate the distance to the turnline
                mf.distancePivotToTurnLine = glm.Distance(mf.pivotAxlePos, closestTurnPt.closePt);

                //point on AB line closest to pivot axle point from ABLine PurePursuit aka where we are
                rEastYT = mf.ABLine.rEastAB;
                rNorthYT = mf.ABLine.rNorthAB;
                isHeadingSameWay = mf.ABLine.isHeadingSameWay;
                double head = mf.ABLine.abHeading;

                if (!isHeadingSameWay) head += Math.PI;
                if (head >= glm.twoPI) head -= glm.twoPI;

                //NV rigid K (sandbox port): fixed construction, handles the tight case with
                //a split + guided reverse leg - replaces the old parallel-then-enter shape
                if (mf.tnl.IsFeatureOn)
                {
                    double kOffset = (mf.tool.width - mf.tool.overlap) * rowSkipsWidth
                        + (isTurnLeft ? mf.tool.offset : -mf.tool.offset);
                    return BuildRigidKTurn(inClosestTurnPt.closePt, head, kOffset);
                }

                //thistance to turnline from where we are
                double turnDiagDistance = mf.distancePivotToTurnLine;

                //moves the point to the crossing with the turnline
                rEastYT += (Math.Sin(head) * turnDiagDistance);
                rNorthYT += (Math.Cos(head) * turnDiagDistance);

                //creates half a circle starting at the crossing point
                ytList.Clear();
                vec3 currentPos = new vec3(rEastYT, rNorthYT, head);
                ytList.Add(currentPos);

                //make semi circle - not quite
                while (Math.Abs(head - currentPos.heading) < 2.2)
                {
                    //Update the position of the car
                    currentPos.easting += pointSpacing * Math.Sin(currentPos.heading);
                    currentPos.northing += pointSpacing * Math.Cos(currentPos.heading);

                    //Which way are we turning?
                    double turnParameter = 1.0;

                    if (isTurnLeft) turnParameter = -1.0;

                    //Update the heading (K exit radius when turn limit lines on)
                    currentPos.heading += (pointSpacing / (mf.tnl.IsFeatureOn ? KExitRadius : youTurnRadius)) * turnParameter;

                    //Add the new coordinate to the path
                    ytList.Add(currentPos);
                }

                //move the half circle to tangent the turnline
                ytList = MoveABTurnInsideTurnLine(ytList, head);

                //if it couldn't be done this will trigger
                if (ytList.Count < 5 || semiCircleIndex == -1)
                {
                    FailCreate();
                    return false;
                }

                //grab the vehicle widths and offsets
                double turnOffset = (mf.tool.width - mf.tool.overlap) * rowSkipsWidth + (isTurnLeft ? mf.tool.offset : -mf.tool.offset);

                //add the tail to first turn
                int count = ytList.Count;
                head = ytList[count - 1].heading;

                vec3 pt;
                for (int i = 1; i <= (int)(3 * turnOffset); i++)
                {
                    pt.easting = ytList[count - 1].easting + (Math.Sin(head) * i * 0.5);
                    pt.northing = ytList[count - 1].northing + (Math.Cos(head) * i * 0.5);
                    pt.heading = 0;
                    ytList.Add(pt);
                }

                //leading in line of turn
                head = mf.ABLine.abHeading;
                if (isHeadingSameWay) head += Math.PI;
                if (head >= glm.twoPI) head -= glm.twoPI;

                for (int a = 0; a < 8; a++)
                {
                    pt.easting = ytList[0].easting + (Math.Sin(head) * 0.511);
                    pt.northing = ytList[0].northing + (Math.Cos(head) * 0.511);
                    pt.heading = ytList[0].heading;
                    ytList.Insert(0, pt);
                }

                //calculate line headings
                vec3[] arr = new vec3[ytList.Count];
                ytList.CopyTo(arr);
                ytList.Clear();

                //headings of line one
                for (int i = 0; i < arr.Length - 1; i++)
                {
                    arr[i].heading = Math.Atan2(arr[i + 1].easting - arr[i].easting, arr[i + 1].northing - arr[i].northing);
                    if (arr[i].heading < 0) arr[i].heading += glm.twoPI;
                    ytList.Add(arr[i]);
                }

                mf.distancePivotToTurnLine = glm.Distance(ytList[0], mf.pivotAxlePos);

                isOutOfBounds = false;
                youTurnPhase = 10;
                turnTooCloseTrigger = false;
                isTurnCreationTooClose = false;
                return true;
            }

            return true;
        }

        // ── NV RIGID TURN BUILDERS (1:1 port of the turn_sim sandbox) ─────────────────
        // See features/05_turn-zone/PORT_REVIEW.md. Rigid construction, minimal freedom:
        //  U: exit circle R_out and entry circle R_in each slide up their own row until
        //     TANGENT to the limit line (2 DOF); joined by the common upper tangent line.
        //     Degenerate (stacked circles) -> level apexes (1 DOF). Too tight: shrink both
        //     radii max -30%, then automatic overshoot (never a folded spike). No tail.
        //  K: same construction, but NO entry radius - the entry is a straight slant at
        //     angle alpha from E0 (d before the new row, on the tangent line), crossing the
        //     row ~2 m (red) - the driver reverses, AB guidance aligns. Entry too close ->
        //     SPLIT into two forward parts joined by a GUIDED reverse leg along the line.
        // All math runs in a local frame: origin on the current row, +Y = travel heading,
        // +X = lateral toward the target row (so left/right turns share one code path).
        private static double AngleDiff(double a, double b)
        {
            double d = a - b;
            while (d > Math.PI) d -= glm.twoPI;
            while (d < -Math.PI) d += glm.twoPI;
            return d;
        }

        // K split state: pending part 2 + stage (0 = none, 1 = part 1 forward,
        // 2 = guided reverse back along part 1, 3 = part 2 forward)
        public List<vec3> kPart2List = new List<vec3>();
        public int kTurnStage = 0;
        private bool kRevReached = false;   // reverse leg has reached the stop point
        private double kRevUx, kRevUy;      // direction of the reverse leg (backing up), 0 = not set
        private double apLastAsked, apLastExtra;

        // ---- REQ 2026-11-16-1 (user 16.11.): K exit and reverse by hand ----
        /// <summary>the driver took the wheel in the K's exit or reverse: AOG stops steering until the forward entry</summary>
        public bool kDriverPaused;

        private bool KSplitRunning
        {
            get { return isYouTurnTriggered && mf.tnl.IsFeatureOn && activeTurnStyle == 1 && (kTurnStage == 1 || kTurnStage == 2); }
        }

        /// <summary>a pulled implement cannot be backed up by the steering: the K's reverse is the driver's</summary>
        public bool KManualReverse
        {
            get { return KSplitRunning && kTurnStage == 2 && mf.tool.isToolTrailing && !mf.tool.isToolTBT; }
        }

        /// <summary>taking the wheel now pauses instead of switching autosteer off (option in the U/K turn tab)</summary>
        public bool KMayPause
        {
            get { return KSplitRunning && (Properties.ToolSettings.Default.setTurn_K_pauseOnTakeover || KManualReverse); }
        }

        /// <summary>AOG does not steer now (status 0 to the module); the forward entry takes over again by itself</summary>
        public bool KSteerHold
        {
            get { return KSplitRunning && (kDriverPaused || KManualReverse); }
        }

        // field fixes 2026-07-10:
        // forward meters held after the reverse leg - a power-shuttle reverser can
        // flip direction without the speed ever dropping under the stop threshold
        private double kFwdHeldDist;
        // reverse distance driven past the stop point (field 2026-07-16: part 2 and
        // the FORWARD cue waited for a full vehicle length of it; REQ 2026-12-02-1: 0.5 m)
        private double kRevExtraDist;
        /// <summary>
        /// REQ 2026-12-02-1 (user 02.12.): reverse past the stop point before part 2 and the FORWARD cue. Part 2 starts at
        /// the stop point, so everything reversed past it was driven straight forward again before the entry turned -
        /// a whole wheelbase of it was too much. The stop point is already judged 0.3 m early along the reverse line.
        /// </summary>
        private const double KRevPastStop = 0.5;
        //field 2026-07-16 diag: throttle for the plan-abort log
        private DateTime lastPlanDiagLog = DateTime.MinValue;
        public int ytRedIndex = -1;     // ytList index from which points draw red
        // REQ 2026-11-06-1: the straight on the new row after a rigid U's entry arc. The turn ends when the
        // vehicle reaches its end (not when the lookahead runs out of path in the middle of the bend).
        public int ytTailStart = -1;
        public double lastTailLen, lastTailAngle, lastOvershootAsked, lastOvershootApplied;
        // REQ 2026-11-16-1: curvature of the path at every ytList point (1/m, + = to the right), filled
        // only by the rigid U builder. The steering in the turn reads it ahead by the lead time.
        public List<double> ytCurv = new List<double>();
        private double ytCurvE0, ytCurvN0;
        public double lastTurnWidthNeeded, lastTransitionLen;
        /// <summary>how far past the row the tractor was sent on purpose for a pulled implement (m)</summary>
        public double lastTrailExtra;
        /// <summary>which maneuver the last-turn numbers belong to: U, K or A (line approach)</summary>
        public char lastTurnKind = ' ';
        /// <summary>true on the fixes where the curvature steering drove the turn; the curvature it asked for (1/m)</summary>
        public bool turnCurvActive;
        public double turnCurvCmd;
        /// <summary>a debounced reverse is being held right now (turn-after-stop arms on it)</summary>
        public bool IsReverseHeld { get { return reverseHeld; } }
        /// <summary>the last turn was driven to the end of its path (not cut short) - self learning counts only those</summary>
        public bool lastEndAtPathEnd;
        /// <summary>turn side as it was when the running / last turn was triggered</summary>
        public bool TriggerSideLeft { get { return savedIsTurnLeft; } }
        public int part2RedIndex = -1;  // red index inside the pending part 2
        private int part2TailStart = -1; // where the entry tail begins inside the pending part 2

        // local frame
        private double frOx, frOy, frTx, frTy, frLx, frLy;

        private void SetTurnFrame(vec3 rowPt, double head)
        {
            frOx = rowPt.easting; frOy = rowPt.northing;
            frTx = Math.Sin(head); frTy = Math.Cos(head);
            frLx = isTurnLeft ? -frTy : frTy;   // lateral unit toward the target row
            frLy = isTurnLeft ? frTx : -frTx;
        }

        private vec2 ToLocal(double e, double n)
        {
            return new vec2((e - frOx) * frLx + (n - frOy) * frLy,
                            (e - frOx) * frTx + (n - frOy) * frTy);
        }

        private vec3 ToWorld(double x, double y)
        {
            return new vec3(frOx + frLx * x + frTx * y, frOy + frLy * x + frTy * y, 0);
        }

        // user 17.11.: the new row of the last built U / K turn, for the self learning - it measures the
        // implement against the row itself from the end of the entry arc on (the turn's own guidance
        // only knows the distance from the turn path there)
        public double learnRowOx, learnRowOy, learnRowLx, learnRowLy, learnRowDist;
        private void SetLearnRow(double o)
        {
            learnRowOx = frOx; learnRowOy = frOy; learnRowLx = frLx; learnRowLy = frLy; learnRowDist = o;
        }

        // last effective-line pick, logged with every build result (field 2026-07-28
        // diag: says WHICH line the forward ray chose for the wrong-end reports)
        public string lastRayDiag = "";

        // meters the ray origin is backed up when the first cast misses - the row
        // point can already sit past the margin-inset effective line, which used to
        // silently fall through to the boundary ring
        private const double rayBackup = 15.0;

        // effective limit polyline in LOCAL coords: the extrapolated drawn line hit by the
        // travel ray, or the boundary turn line (closed ring) when no line is hit there
        private bool TryGetLocalEff(double head, out List<vec2> eff)
        {
            eff = null;
            List<vec2> world = mf.tnl.GetEffPolylineByRay(new vec2(frOx, frOy), head,
                out int rayLine, out double rayDist);
            if (world == null)
            {
                vec2 backed = new vec2(frOx - Math.Sin(head) * rayBackup,
                                       frOy - Math.Cos(head) * rayBackup);
                world = mf.tnl.GetEffPolylineByRay(backed, head, out rayLine, out rayDist);
                if (world != null) rayDist -= rayBackup;
            }

            if (world != null)
            {
                lastRayDiag = "eff line " + rayLine + " at " + rayDist.ToString("F1") + " m";
            }
            else
            {
                lastRayDiag = "no eff line hit, boundary ring fallback";
                if (mf.bnd.bndList.Count == 0 || mf.bnd.bndList[0].turnLine.Count < 3) return false;
                var tl = mf.bnd.bndList[0].turnLine;
                world = new List<vec2>(tl.Count + 1);
                for (int i = 0; i < tl.Count; i++) world.Add(new vec2(tl[i].easting, tl[i].northing));
                world.Add(new vec2(tl[0].easting, tl[0].northing));
            }
            eff = new List<vec2>(world.Count);
            for (int i = 0; i < world.Count; i++) eff.Add(ToLocal(world[i].easting, world[i].northing));
            return true;
        }

        // TOP crossing (largest local y) of the vertical x = e with the polyline
        private static bool CrossTop(List<vec2> eff, double x, out double y)
        {
            y = double.MinValue; bool hit = false;
            for (int i = 0; i < eff.Count - 1; i++)
            {
                double ax = eff[i].easting, bx = eff[i + 1].easting;
                if ((ax - x) * (bx - x) <= 0 && Math.Abs(bx - ax) > 1e-9)
                {
                    double t = (x - ax) / (bx - ax);
                    double yy = eff[i].northing + t * (eff[i + 1].northing - eff[i].northing);
                    if (!hit || yy > y) { y = yy; hit = true; }
                }
            }
            return hit;
        }

        // highest center y so the whole circle (center x = cx, radius R) stays under eff
        private static double FitCircleY(List<vec2> eff, double cx, double R, double step)
        {
            double y = double.MaxValue;
            for (int i = 0; i < eff.Count - 1; i++)
            {
                double ax = eff[i].easting, ay = eff[i].northing;
                double dx = eff[i + 1].easting - ax, dy = eff[i + 1].northing - ay;
                double len = Math.Sqrt(dx * dx + dy * dy);
                int m = Math.Max(1, (int)Math.Ceiling(len / step));
                for (int j = 0; j <= m; j++)
                {
                    double x = ax + dx * j / m, ddx = x - cx;
                    if (Math.Abs(ddx) < R)
                    {
                        double cand = ay + dy * j / m - Math.Sqrt(R * R - ddx * ddx);
                        if (cand < y) y = cand;
                    }
                }
            }
            return y;   // double.MaxValue = line nowhere above the circle span
        }

        // Laplacian smoothing, endpoints fixed (hardcoded 15 passes at the call sites)
        private static void SmoothLocal(List<vec2> p, int passes)
        {
            if (passes <= 0 || p.Count < 5) return;
            var q = new vec2[p.Count];
            for (int k = 0; k < passes; k++)
            {
                p.CopyTo(q);
                for (int i = 1; i < p.Count - 1; i++)
                {
                    p[i] = new vec2((q[i - 1].easting + 2 * q[i].easting + q[i + 1].easting) / 4.0,
                                    (q[i - 1].northing + 2 * q[i].northing + q[i + 1].northing) / 4.0);
                }
            }
        }

        // rigid-ensemble shift toward the field when the limit line dips into the path (V)
        private static void ShiftUnderEff(List<vec2> p1, List<vec2> p2, List<vec2> eff)
        {
            double viol = 0;
            for (int i = 0; i < p1.Count; i++)
                if (CrossTop(eff, p1[i].easting, out double yy)) viol = Math.Min(viol, yy - p1[i].northing);
            if (p2 != null)
                for (int i = 0; i < p2.Count; i++)
                    if (CrossTop(eff, p2[i].easting, out double yy)) viol = Math.Min(viol, yy - p2[i].northing);
            if (viol < 0)
            {
                for (int i = 0; i < p1.Count; i++) p1[i] = new vec2(p1[i].easting, p1[i].northing + viol);
                if (p2 != null)
                    for (int i = 0; i < p2.Count; i++) p2[i] = new vec2(p2[i].easting, p2[i].northing + viol);
            }
        }

        private List<vec3> LocalToWorldPath(List<vec2> pl)
        {
            var outp = new List<vec3>(pl.Count);
            for (int i = 0; i < pl.Count; i++) outp.Add(ToWorld(pl[i].easting, pl[i].northing));
            for (int i = 0; i < outp.Count - 1; i++)
            {
                double hh = Math.Atan2(outp[i + 1].easting - outp[i].easting, outp[i + 1].northing - outp[i].northing);
                if (hh < 0) hh += glm.twoPI;
                outp[i] = new vec3(outp[i].easting, outp[i].northing, hh);
            }
            if (outp.Count > 1)
                outp[outp.Count - 1] = new vec3(outp[outp.Count - 1].easting, outp[outp.Count - 1].northing, outp[outp.Count - 2].heading);
            return outp;
        }

        //field 2026-07-28 diag: throttle for the wrong-end rejection log below
        private DateTime lastWrongEndLog = DateTime.MinValue;

        private bool FinishRigidPath(List<vec2> p1, int redStart, List<vec2> p2, int p2Red, int tailStart = -1)
        {
            if (p1.Count < 6) { FailCreate(); return false; }

            var w1 = LocalToWorldPath(p1);
            if (glm.Distance(w1[0], mf.pivotAxlePos) < 3) { FailCreate(); return false; }

            //field 2026-07-28: a start behind the vehicle = wrong-end build; committed,
            //it would park at phase 10 waiting for a trigger that never comes. No
            //FailCreate latch - the next fix retries with fresher geometry.
            double startFwd = (w1[0].easting - mf.pivotAxlePos.easting) * frTx
                            + (w1[0].northing - mf.pivotAxlePos.northing) * frTy;
            if (startFwd < -2.0)
            {
                if ((DateTime.UtcNow - lastWrongEndLog).TotalSeconds > 15)
                {
                    lastWrongEndLog = DateTime.UtcNow;
                    Log.EventWriter("Rigid turn rejected: start " + (-startFwd).ToString("F1")
                        + " m behind vehicle, " + lastRayDiag);
                }
                return false;
            }

            ytList.Clear();
            ytList.AddRange(w1);
            ytRedIndex = redStart;
            ytTailStart = tailStart;

            kPart2List.Clear();
            kTurnStage = 0;
            kFwdHeldDist = 0;
            kRevExtraDist = 0;
            part2RedIndex = -1;
            if (p2 != null && p2.Count > 3)
            {
                kPart2List.AddRange(LocalToWorldPath(p2));
                part2RedIndex = p2Red;
                kTurnStage = 1;
            }

            mf.distancePivotToTurnLine = glm.Distance(ytList[0], mf.pivotAxlePos);
            isOutOfBounds = false;
            youTurnPhase = 10;
            turnTooCloseTrigger = false;
            isTurnCreationTooClose = false;

            //field 2026-07-28 diag: one line per created turn - enough to see at which
            //end and off which limit line every maneuver was anchored
            Log.EventWriter("Rigid turn built: start " + mf.distancePivotToTurnLine.ToString("F1")
                + " m ahead, " + (isTurnLeft ? "left" : "right") + " skip " + rowSkipsWidth
                + ", " + lastRayDiag);
            return true;
        }

        // ===== REQ 2026-11-16-1: U-turn with curvature transitions =====
        // The steering cannot jump from straight to full lock. Every arc of the turn is entered and
        // left over a transition whose length comes from how fast the wheels turn and how fast the
        // tractor drives, so the path is one the tractor can actually follow.

        /// <summary>speed (km/h) the "does a U fit" question is answered for (user 16.11.: turns are driven up to 6)</summary>
        private const double turnPlanSpeed = 6.0;
        /// <summary>share of the tractor's tightest turn the plan uses; the rest is left for corrections</summary>
        private const double turnCurvReserve = 0.9;

        // ---- REQ 2026-11-16-1: steering command limiter (rate + acceleration) and feedback filter ----
        private double limAngle, limRate;
        private bool limInit;
        private DateTime limTime = DateTime.MinValue;
        private double fbFilt;
        private bool fbFiltOn;
        private DateTime fbFiltTime = DateTime.MinValue;

        /// <summary>Command limits from the tractor's steering: speed 1.2 x measured, acceleration measured (or 4 x speed per s).</summary>
        private void GetSteerLimits(out double vMax, out double aMax)
        {
            var veh = Properties.VehicleSettings.Default;
            double rate = Math.Max(5.0, Math.Min(60.0, veh.setTurn_steerRate));
            vMax = 1.2 * rate;
            aMax = veh.setTurn_steerAccel > 1.0 ? Math.Min(600.0, veh.setTurn_steerAccel) : 4.0 * rate;
        }

        /// <summary>Restart the limiter and the filter from the wheels as they stand (at the trigger).</summary>
        public void ResetSteerLimiter()
        {
            limInit = false;
            fbFiltOn = false;
        }

        private double LimitSteerCommand(double cmd)
        {
            DateTime now = DateTime.UtcNow;
            double dt = (now - limTime).TotalSeconds;
            limTime = now;
            if (!limInit || dt > 1.0)
            {
                limInit = true;
                limAngle = mf.mc.actualSteerAngleDegrees;
                limRate = 0;
                if (dt > 1.0 || dt <= 0) return LimitClamp(limAngle);
            }
            if (dt <= 0) return LimitClamp(limAngle);
            if (dt > 0.3) dt = 0.3;
            GetSteerLimits(out double vMax, out double aMax);

            //the speed wanted to reach cmd, capped so the move can still be stopped in time
            double err = cmd - limAngle;
            double vStop = Math.Sqrt(2.0 * aMax * Math.Abs(err));
            double vWant = Math.Sign(err) * Math.Min(vMax, Math.Min(vStop, Math.Abs(err) / dt));
            double dv = vWant - limRate, dvMax = aMax * dt;
            if (dv > dvMax) dv = dvMax; else if (dv < -dvMax) dv = -dvMax;
            limRate += dv;
            limAngle += limRate * dt;
            return LimitClamp(limAngle);
        }

        private double LimitClamp(double a)
        {
            double m = mf.vehicle.maxSteerAngle;
            return a > m ? m : (a < -m ? -m : a);
        }

        /// <summary>Tangent direction at a path point: halfway between the segments before and after it.</summary>
        private double VertexHeading(int i)
        {
            int n = ytList.Count;
            if (n < 2) return 0;
            if (i <= 0) return ytList[0].heading;
            if (i >= n - 1) return ytList[n - 2].heading;
            double a = ytList[i - 1].heading, b = ytList[i].heading;
            double h = a + (AngleDiff(b, a) * 0.5);
            if (h < 0) h += glm.twoPI; else if (h >= glm.twoPI) h -= glm.twoPI;
            return h;
        }

        // feedback of the turn steering: back onto the path over about 2.5 m of travel, no overshoot
        private const double turnGainOffset = 0.16;    // 1/m2 : curvature per metre off the path
        private const double turnGainHeading = 0.8;    // 1/m  : curvature per radian of heading error

        // sig: own curvature rate of this turn (1/m per m), 0 = the path's sigma (the S back onto the row
        // is gentler than the turn itself)
        private struct CurvSeg { public bool line, dip; public double len, D, kmax, kdip, sig; public int sgn; }
        private static CurvSeg SegLine(double len) { return new CurvSeg { line = true, len = len }; }
        private static CurvSeg SegTurn(double D, int sgn, double kmax) { return new CurvSeg { D = D, sgn = sgn, kmax = kmax }; }
        /// <summary>One turn that eases off to kdip in its middle: kdip = kmax is a plain turn, 0 is two turns back to back.</summary>
        private static CurvSeg SegDip(double D, int sgn, double kmax, double kdip) { return new CurvSeg { dip = true, D = D, sgn = sgn, kmax = kmax, kdip = kdip }; }

        /// <summary>
        /// Path from a list of straights and turns, start (0,0) heading +y, heading clockwise. A turn
        /// ramps its curvature up at sigma (1/m per m) to kmax (or less when the turn is short), holds
        /// it and ramps down again; its total heading change is D.
        /// </summary>
        private static List<vec2> BuildCurvPath(IList<CurvSeg> segs, double sigma, double ds, List<int> marks)
        {
            var pts = new List<vec2>(512);
            double x = 0, y = 0, h = 0;
            pts.Add(new vec2(0, 0));
            for (int g = 0; g < segs.Count; g++)
            {
                if (marks != null) marks.Add(pts.Count - 1);
                CurvSeg sg = segs[g];
                if (sg.line)
                {
                    if (sg.len < 1e-6) continue;
                    int n = Math.Max(1, (int)Math.Round(sg.len / ds));
                    double dl = sg.len / n;
                    for (int i = 0; i < n; i++) { x += Math.Sin(h) * dl; y += Math.Cos(h) * dl; pts.Add(new vec2(x, y)); }
                    continue;
                }
                if (sg.D < 1e-5 || sg.kmax < 1e-6) continue;
                double sgm = sg.sig > 0 ? sg.sig : sigma;
                double kp, Lc, La, Ld = 0, kd = 0;
                if (sg.dip)
                {
                    // peak such that even the full dip (two turns of D/2) still reaches it
                    kp = Math.Min(sg.kmax, Math.Sqrt(sg.D / 2 * sgm));
                    kd = Math.Max(0, Math.Min(kp, sg.kdip));
                    Lc = kp / sgm;
                    Ld = (kp - kd) / sgm;
                    La = Math.Max(0, (sg.D - kp * Lc - (kp + kd) * Ld) / (2 * kp));   // hold, each side
                }
                else
                {
                    kp = Math.Min(sg.kmax, Math.Sqrt(sg.D * sgm));
                    Lc = kp / sgm;
                    La = Math.Max(0, (sg.D - kp * Lc) / kp);
                }
                double tot = sg.dip ? 2 * Lc + 2 * La + 2 * Ld : 2 * Lc + La;
                int m = Math.Max(2, (int)Math.Round(tot / ds));
                double dm = tot / m;
                for (int i = 0; i < m; i++)
                {
                    double u = (i + 0.5) * dm;
                    double k;
                    if (!sg.dip) k = u < Lc ? kp * u / Lc : (u < Lc + La ? kp : kp * (tot - u) / Lc);
                    else if (u < Lc) k = kp * u / Lc;
                    else if (u < Lc + La) k = kp;
                    else if (u < Lc + La + Ld) k = kp - sgm * (u - Lc - La);
                    else if (u < Lc + La + 2 * Ld) k = kd + sgm * (u - Lc - La - Ld);
                    else if (u < Lc + 2 * La + 2 * Ld) k = kp;
                    else k = kp * (tot - u) / Lc;
                    k *= sg.sgn;
                    double hm = h + k * dm / 2;
                    x += Math.Sin(hm) * dm; y += Math.Cos(hm) * dm; h += k * dm;
                    pts.Add(new vec2(x, y));
                }
            }
            return pts;
        }

        /// <summary>
        /// The end every entry onto a row shares (U, K, line approach - REQ 2026-11-16-1): the entry
        /// turn, the way back from the side offset dOff (+ = the turn ends beyond the row) and a
        /// straight of max(3 m, 2 s) on the row. The row takes over at the end of the straight.
        ///
        /// User 16.11.: the way back is no separate S after the tractor has gone straight - the entry
        /// turn simply goes on by gam and one counter-turn of gam (gentler: its own wheel angle and
        /// steering speed limits) brings it parallel onto the row; the wheels unwind from the turn
        /// straight into the counter-turn. Under the minimum offset there is no way back at all: the
        /// path ends parallel, dOff beyond, and the row guidance takes the last centimetres.
        /// Returned: the (changed) entry turn first; tailIdx = the first segment after it.
        /// </summary>
        private List<CurvSeg> EntryOntoRow(CurvSeg entry, double dOff, double sigma, double speed, out double gam, out int tailIdx)
        {
            var segs = new List<CurvSeg>(3);
            gam = 0;
            tailIdx = 1;
            CurvSeg counter = default(CurvSeg);
            bool hasCounter = false;
            if (Math.Abs(dOff) >= SMinOffset() && !entry.line)
            {
                SLimits(speed, out double kS, out double sigS);
                double H = entry.sgn * entry.D;
                double rx = Math.Cos(H), ry = -Math.Sin(H);             // right of travel at the row heading
                List<vec2> e0 = BuildCurvPath(new[] { entry }, sigma, 0.1, null);
                double x0 = e0[e0.Count - 1].easting, y0 = e0[e0.Count - 1].northing;

                //how far towards the row (from where the plain entry turn ends) a given gam brings it
                double Back(double g, out CurvSeg e2, out CurvSeg c)
                {
                    e2 = entry; e2.D = entry.D + g;
                    c = new CurvSeg { D = Math.Abs(g), sgn = g > 0 ? -entry.sgn : entry.sgn, kmax = kS, sig = sigS };
                    List<vec2> p = BuildCurvPath(new[] { e2, c }, sigma, 0.1, null);
                    return entry.sgn * (((p[p.Count - 1].easting - x0) * rx) + ((p[p.Count - 1].northing - y0) * ry));
                }

                double lo = dOff > 0 ? 0 : -Math.Min(1.2, entry.D - 0.02), hi = dOff > 0 ? 1.2 : 0;
                if (hi > lo)
                {
                    for (int i = 0; i < 30; i++)
                    {
                        double mid = (lo + hi) / 2;
                        if (Back(mid, out _, out _) < dOff) lo = mid; else hi = mid;
                    }
                    gam = (lo + hi) / 2;
                    Back(gam, out entry, out counter);
                    hasCounter = Math.Abs(gam) > 1e-4;
                }
            }
            segs.Add(entry);
            if (hasCounter) segs.Add(counter);
            segs.Add(SegLine(Math.Max(3.0, 2.0 * speed)));
            return segs;
        }

        /// <summary>side offset under which the path does not come back onto the row by itself (m)</summary>
        private static double SMinOffset()
        {
            double v = Properties.VehicleSettings.Default.setTurn_S_minOffset;
            return v < 0 ? 0 : (v > 1.0 ? 1.0 : v);
        }

        /// <summary>the counter-turn back onto the row: wheel angle and steering speed limits as curvature</summary>
        private static void SLimits(double speed, out double kS, out double sigS)
        {
            var veh = Properties.VehicleSettings.Default;
            double wb = Math.Abs(veh.setVehicle_wheelbase);
            if (wb < 0.5) wb = 3.0;
            double ang = Math.Max(3.0, Math.Min(35.0, veh.setTurn_S_maxAngle));
            double rate = Math.Max(1.0, Math.Min(Math.Min(60.0, veh.setTurn_S_steerRate), Math.Max(5.0, veh.setTurn_steerRate)));
            kS = Math.Tan(glm.toRadians(ang)) / wb;
            sigS = glm.toRadians(rate) / (wb * Math.Max(0.5, speed));
        }

        /// <summary>Drop points closer than minGap to the one kept before them (joins of pieces).</summary>
        private static void DropClose(List<vec2> p, double minGap)
        {
            if (p == null || p.Count < 3) return;
            var q = new List<vec2>(p.Count) { p[0] };
            for (int i = 1; i < p.Count - 1; i++)
            {
                vec2 a = q[q.Count - 1];
                double dx = p[i].easting - a.easting, dy = p[i].northing - a.northing;
                if ((dx * dx) + (dy * dy) >= minGap * minGap) q.Add(p[i]);
            }
            q.Add(p[p.Count - 1]);
            p.Clear(); p.AddRange(q);
        }

        private static double CurvEndX(IList<CurvSeg> segs, double sigma)
        {
            List<vec2> p = BuildCurvPath(segs, sigma, 0.1, null);
            return p[p.Count - 1].easting;
        }

        /// <summary>How fast the path curvature may change per metre (1/m per m) at this speed (m/s).</summary>
        private double TurnSigma(double speed)
        {
            double wb = Math.Abs(Properties.VehicleSettings.Default.setVehicle_wheelbase);
            if (wb < 0.5) wb = 3.0;
            double rate = Math.Max(5.0, Math.Min(60.0, Properties.VehicleSettings.Default.setTurn_steerRate));
            return glm.toRadians(rate) / (wb * Math.Max(0.5, speed));
        }

        /// <summary>The U radii the plan works with: the implement's wish, never tighter than the tractor allows with the reserve.</summary>
        private void PlanRadii(out double rOut, out double rIn)
        {
            double floor = MinTurnRadius() / turnCurvReserve;
            rOut = Math.Max(UOutRadius, floor);
            rIn = Math.Max(UInRadius, floor);
            if (rOut < 1.0) rOut = 1.0;
            if (rIn < 1.0) rIn = 1.0;
        }

        private double uwRo = -1, uwRi = -1, uwSig = -1, uwVal;

        /// <summary>Smallest spacing a U with transitions fits into at this speed (km/h).</summary>
        public double UTurnMinWidth(double kmh)
        {
            PlanRadii(out double rOut, out double rIn);
            double sigma = TurnSigma(kmh / 3.6);
            if (rOut == uwRo && rIn == uwRi && sigma == uwSig) return uwVal;
            double kT = Math.Max(1.0 / rOut, 1.0 / rIn);
            uwVal = CurvEndX(new[] { SegTurn(Math.PI, 1, kT) }, sigma);
            uwRo = rOut; uwRi = rIn; uwSig = sigma;
            return uwVal;
        }

        // ===== REQ 2026-12-02-1: still picture of the U and the K in the U/K tab =====

        /// <summary>
        /// A turn for the picture, in the turn frame (x towards the new row, y forward, start of the lead-in at 0,0):
        /// what is driven forward first, the reverse (K only) and the forward part after it. Limit = the limit line
        /// the path sits 0.2 m under, Spacing = the distance to the new row.
        /// </summary>
        public sealed class TurnSketch
        {
            public List<vec2> Fwd1 = new List<vec2>(), Rev = new List<vec2>(), Fwd2 = new List<vec2>();
            public double Limit, Spacing;
        }

        // ===== REQ 2026-12-02-2: auto turn without a plan =====

        /// <summary>auto turn on with turn lines, but no plan running: the passes are picked by the rules below</summary>
        public bool NoPlanAutoTurn
        {
            get { return mf.tnl.IsFeatureOn && isYouTurnBtnOn && !mf.plan.IsRuntimeOn; }
        }

        /// <summary>
        /// How far forward the entry turn needs (m): a 90 degree turn at the entry radius with its steering ramps, as the
        /// line approach drives it from the turn line onto the row (the K has the U's entry), + 0.3 m.
        /// </summary>
        public double EntryReach()
        {
            PlanRadii(out _, out double rIn);
            double sigma = TurnSigma(turnPlanSpeed / 3.6);
            List<vec2> p = BuildCurvPath(new[] { SegTurn(Math.PI / 2, 1, 1.0 / rIn) }, sigma, 0.1, null);
            return p[p.Count - 1].northing + 0.3;
        }

        /// <summary>The entry onto the row as the line approach builds it, for one turn angle (REQ 2026-12-02-3).</summary>
        private struct ApGeo { public double R, Sigma, D, Asked, Extra, DStart, Need; }

        /// <summary>
        /// The line approach's entry geometry for a turn of delta (rad, the sign gives the side): radius, steering
        /// transition, the tangent distance d from the corner, the learned side offset and the pulled implement's run past
        /// the row, where the turn starts on the line and the lateral room it needs from the pass (need). One place, so the
        /// pass pick without a plan asks exactly what the approach will ask (owner 02.12.: no gap where the approach has no arc).
        /// </summary>
        private ApGeo ApproachGeometry(double delta)
        {
            double absDelta = Math.Abs(delta);
            //REQ 2026-11-16-1: the entry onto the row is the same kind of turn as the U's - with
            //curvature transitions the steering can follow - so its tangent points sit further from
            //the corner than R * tan(delta / 2) of a plain arc. A turn that is symmetric about its
            //bisector ends at (T sin delta, T + T cos delta), which gives T from where it ends.
            PlanRadii(out _, out double rPlanIn);
            double R = Math.Max(2.0, rPlanIn);
            double apSigma = TurnSigma(turnPlanSpeed / 3.6);
            List<vec2> entryTurn = BuildCurvPath(new[] { SegTurn(absDelta, 1, 1.0 / R) }, apSigma, 0.2, null);
            double sinDelta = Math.Sin(absDelta);
            double d = sinDelta > 0.05 ? entryTurn[entryTurn.Count - 1].easting / sinDelta : R * Math.Tan(0.5 * absDelta);

            //room for the entry arc: the fillet eats d*sin(delta) of lateral offset, plus
            //half a machine width the driver asked for (2026-08-15) - that margin doubles
            //as the hysteresis that keeps this from flapping right at the threshold
            //user 16.11.: the entry onto the row gets the learned side offset of the side it turns to,
            //like the U - a pulled implement cuts this corner just the same. The turn then ends that far
            //beyond the row (it starts later on the line by dOff / sin(delta)) and comes back over the
            //counter-turn of EntryOntoRow.
            //(16.11. evening: + the run past the row a pulled implement needs, tried out on this entry
            //exactly as the U does - the learned part alone is near 0 for a pulled implement)
            double apAsked = sinDelta > 0.05 ? UOffsetForSide(delta < 0) : 0;
            double apExtra = sinDelta > 0.05
                ? FindTrailExtra(x =>
                {
                    double ox = x;      // user 17.11.: geometry alone, the offset goes on top
                    List<vec2> tp = BuildCurvPath(EntryOntoRow(SegTurn(absDelta, 1, 1.0 / R), ox, apSigma, turnPlanSpeed / 3.6, out _, out _), apSigma, 0.25, null);
                    double ds0 = d - (ox / sinDelta);       // the crossing with the row, from the turn start
                    for (int i = 0; i < tp.Count; i++) tp[i] = new vec2(tp[i].easting, tp[i].northing - ds0);
                    return tp;
                }, 0, 0, absDelta)
                : 0;
            double dStart = sinDelta > 0.05 ? d - (apAsked + apExtra) / sinDelta : d;
            return new ApGeo
            {
                R = R, Sigma = apSigma, D = d, Asked = apAsked, Extra = apExtra, DStart = dStart,
                Need = dStart * sinDelta + 0.5 * mf.tool.width
            };
        }

        /// <summary>the pass pick moves on while the arc onto the old pass still fits by this much (m)</summary>
        private const double PassAheadMargin = 0.5;

        private string needCacheKey;
        private readonly Dictionary<int, double> needCache = new Dictionary<int, double>();

        /// <summary>
        /// REQ 2026-12-02-3: the lateral room (m) the line approach needs from the pass to build its arc, for a tractor
        /// heading along the headland at the line heading given - the same ApproachGeometry the approach uses. Which way
        /// the row is entered is not known here without probing the field every fix, so both ways count (each with the
        /// side it turns to) and the larger wins. Kept per 2 degrees of turn: with a pulled implement one answer builds
        /// a dozen paths.
        /// </summary>
        private double PassAheadNeed(double lineHeading)
        {
            PlanRadii(out _, out double rIn);
            var tool = mf.tool;
            string key = rIn + "|" + UOffsetForSide(true) + "|" + UOffsetForSide(false) + "|" + tool.width + "|" + tool.hitchLength
                + "|" + tool.trailingHitchLength + "|" + tool.isToolTrailing + "|" + tool.isToolTBT;
            if (key != needCacheKey) { needCache.Clear(); needCacheKey = key; }

            double best = -1;
            foreach (double lh in new[] { lineHeading, lineHeading + Math.PI })
            {
                double delta = AngleDiff(lh, mf.fixHeading);
                double absDelta = Math.Abs(delta);
                if (absDelta > approachTurnMax || absDelta < approachTurnMin) continue;
                int q = (int)Math.Round(glm.toDegrees(delta) / 2.0);
                if (!needCache.TryGetValue(q, out double need))
                {
                    need = ApproachGeometry(glm.toRadians(q * 2.0)).Need;
                    needCache[q] = need;
                }
                if (need > best) best = need;
            }
            return best < 0 ? EntryReach() : best + PassAheadMargin;
        }

        /// <summary>
        /// REQ 2026-12-02-3 (owner 02.12.): the turn's target without a plan. S = the skip on the HUD (0 = the pass
        /// beside, the setting less one) is the one to keep; when that pass is worked or outside the field, try S+1,
        /// S-1, S+2, S-2 ... up to 5 either way (none under 0) and take the first free pass inside the field. Only on
        /// the turn side - the arrow changes the side. Returns the lanes over (rowSkipsWidth), or -1: nothing free.
        /// </summary>
        private int NoPlanPickLane(bool isAB)
        {
            int s = Math.Max(0, Properties.Settings.Default.set_youSkipWidth - 1);
            int cur = isAB ? mf.ABLine.howManyPathsAway : mf.curve.howManyPathsAway;
            bool same = isAB ? mf.ABLine.isHeadingSameWay : mf.curve.isHeadingSameWay;
            int dir = ((isTurnLeft && !same) || (!isTurnLeft && same)) ? 1 : -1;     // as GetNextNotWorkedTrack
            bool haveTrk = mf.trk.idx >= 0 && mf.trk.idx < mf.trk.gArr.Count;
            double w = mf.tool.width - mf.tool.overlap;
            for (int k = 0; k <= 10; k++)
            {
                int u = s + (k == 0 ? 0 : (k % 2 == 1 ? (k + 1) / 2 : -(k / 2)));      // S, S+1, S-1, S+2, S-2 ...
                if (u < 0) continue;
                int lane = u + 1;
                if (haveTrk && mf.trk.gArr[mf.trk.idx].workedTracks.Contains(cur + dir * lane)) continue;
                double turnOffset = w * lane + (isTurnLeft ? -mf.tool.offset * 2.0 : mf.tool.offset * 2.0);
                if (!NoPlanTargetInField(Math.Abs(turnOffset))) continue;
                return lane;
            }
            return -1;
        }

        /// <summary>
        /// Rule A (owner 02.12.): autosteer off, no plan, the tractor across the rows (over 45 degrees): the pass to guide
        /// to is the first one IN FRONT of the tractor (the way it faces - also while reversing, never one behind it) that
        /// is far enough for the entry turn. Worked out from the position alone: standing changes nothing, backing up may
        /// bring a nearer pass while it is still in front. refDist = the guidance look point in pass units (pass n has
        /// its centre at n), lineHeading = the line's heading there, look = the point refDist was measured at.
        /// </summary>
        public bool TryPassAhead(double refDist, double lineHeading, vec2 look, out int idx)
        {
            idx = 0;
            if (!NoPlanAutoTurn || mf.isBtnAutoSteerOn || isYouTurnTriggered) return false;
            double w = mf.tool.width - mf.tool.overlap;
            if (w < 0.1) return false;
            double s = Math.Sin(mf.fixHeading - lineHeading);
            if (Math.Abs(s) < 0.7071) return false;                 // along the rows: the nearest pass, as stock
            //refDist was measured at the look point ahead of the pivot - back to the pivot (right of the line = +)
            vec3 piv = mf.pivotAxlePos;
            double rx = Math.Cos(lineHeading), ry = -Math.Sin(lineHeading);
            double p = refDist + ((((piv.easting - look.easting) * rx) + ((piv.northing - look.northing) * ry)) / w);
            //REQ 2026-12-02-3: the room the approach itself will ask for (+ margin) - with less, the pick still held a
            //pass the approach could only lead back to along the straight, and engaging drove the cross line
            double need = PassAheadNeed(lineHeading) / w;
            idx = s > 0 ? (int)Math.Ceiling(p + need - 1e-6) : (int)Math.Floor(p - need + 1e-6);
            return true;
        }

        private const double lineHoldMargin = 0.5;

        /// <summary>
        /// REQ 2026-12-03-1 (owner 03.12.): "on the line" - the ONE test the line pick (HoldLine), the plan's pass
        /// (PlanSeed through HoldLine) and the line approach all use: no more than half a working width + 0,5 m off the
        /// line and along it within 45 deg (either way along the row).
        /// </summary>
        public bool IsOnLine(double off, double angleToLine)
        {
            double w = mf.tool.width - mf.tool.overlap;
            return Math.Abs(off) <= 0.5 * w + lineHoldMargin && Math.Abs(Math.Sin(angleToLine)) < 0.7071;
        }

        private bool turnDroppedOffLine;

        /// <summary>
        /// REQ 2026-12-03-2 (owner 03.12.): with a plan, a turn that has not started belongs to a vehicle on its pass.
        /// Stepped off it by a full working width (the plan's step-off measure, at least 3 m) - away to refill, round an
        /// obstacle, along the headland - the drawn turn is dropped and not built again while the vehicle stays off:
        /// driven from there it would start far from the tractor, and fired by hand-driving through its trigger window
        /// it took over autosteer instead of the line approach. Off the line the approach applies; back on the line the
        /// turn is drawn again as always. True = no turn now (the caller skips building and triggering it).
        /// </summary>
        public bool DropTurnOffLine()
        {
            if (!mf.tnl.IsFeatureOn || !isYouTurnBtnOn || isYouTurnTriggered || !mf.plan.IsRuntimeOn
                || mf.trk.idx < 0 || mf.trk.idx >= mf.trk.gArr.Count)
            {
                turnDroppedOffLine = false;
                return false;
            }

            double lateral = mf.trk.gArr[mf.trk.idx].mode == TrackMode.AB
                ? mf.ABLine.distanceFromCurrentLinePivot : mf.curve.distanceFromCurrentLinePivot;
            double off = Math.Abs(lateral);
            if (off < Math.Max(CTurnPlan.passDoneStepMin, mf.tool.width - mf.tool.overlap))
            {
                if (turnDroppedOffLine) Log.EventWriter("Turn: back on the pass (" + off.ToString("N1") + " m off) - turn drawn again");
                turnDroppedOffLine = false;
                return false;
            }

            if (youTurnPhase != 0 || ytList.Count > 0) ResetCreatedYouTurn();
            if (!turnDroppedOffLine)
                Log.EventWriter("Turn: " + off.ToString("N1") + " m off the pass (a full working width) - turn dropped, the line approach applies");
            turnDroppedOffLine = true;
            return true;
        }

        private int planHeldLogged = int.MinValue;

        /// <summary>
        /// REQ 2026-12-03-1: the plan's first open pass as the line pick - with the auto turn on and no turn running,
        /// whatever autosteer does (it was autosteer OFF only, so engaging / dropping autosteer moved the line), never over
        /// a pass the turn holds. Off the line only: HoldLine runs after it and keeps the line being driven.
        /// </summary>
        public bool PlanSeed(bool passPinned, int cur, out int idx)
        {
            idx = 0;
            if (isYouTurnTriggered || !isYouTurnBtnOn || !mf.plan.TryGuidanceOffset(out idx)) return false;
            if (!passPinned) return true;
            if (idx != cur && planHeldLogged != cur)
            {
                planHeldLogged = cur;
                Log.EventWriter("Plan pass " + idx + " waits - pass " + cur + " is held by the turn");
            }
            return false;
        }
        private int holdLoggedOn = int.MinValue, holdLoggedPick = int.MinValue;

        /// <summary>
        /// REQ 2026-12-03-1 (owner 03.12.): the line being driven along the row stays the guidance line until the vehicle
        /// leaves it by more than half a working width + 0,5 m - only then does the pick (the plan's first open pass with
        /// autosteer off, else the nearest) move it. Autosteer on or off never moves it. Across the rows (over 45 deg) the
        /// pick ahead / the plan decide as before. refDist in passes at the look point, lastIdx = the pass the line is on.
        /// </summary>
        public bool HoldLine(double refDist, int lastIdx, int pick, bool lineValid, double lineHeading)
        {
            if (!lineValid || pick == lastIdx || !mf.tnl.IsFeatureOn || !isYouTurnBtnOn || isYouTurnTriggered) return false;
            double w = mf.tool.width - mf.tool.overlap;
            if (w < 0.1) return false;
            double off = Math.Abs(refDist - lastIdx) * w;
            if (!IsOnLine(off, mf.fixHeading - lineHeading)) return false;
            if (holdLoggedOn != lastIdx || holdLoggedPick != pick)
            {
                holdLoggedOn = lastIdx; holdLoggedPick = pick;
                Log.EventWriter("Line held on pass " + lastIdx + " (" + off.ToString("N1") + " m off it) - pick " + pick
                    + " waits until the vehicle leaves it");
            }
            return true;
        }

        /// <summary>
        /// Rule B (owner 02.12.): without a plan the turn's target pass must lie inside the field - probed 3 and 10 m back
        /// from the pivot along the row, moved sideways by the turn offset to the turn side, inside the turn area.
        /// No boundary: nothing to judge, true.
        /// </summary>
        private bool NoPlanTargetInField(double turnOffset)
        {
            if (mf.bnd.bndList.Count == 0) return true;
            double h = mf.fixHeading, side = isTurnLeft ? -1.0 : 1.0;
            double fx = Math.Sin(h), fy = Math.Cos(h), rx = Math.Cos(h) * side, ry = -Math.Sin(h) * side;
            foreach (double back in new[] { 3.0, 10.0 })
            {
                var pt = new vec3(mf.pivotAxlePos.easting - (fx * back) + (rx * turnOffset),
                    mf.pivotAxlePos.northing - (fy * back) + (ry * turnOffset), h);
                if (mf.bnd.IsPointInsideTurnArea(pt) == 0) return true;
            }
            return false;
        }

        private DateTime noTargetLogged = DateTime.MinValue;

        /// <summary>rule B: no pass to turn to on this side - nothing drawn, the turn waits (logged every 20 s at most)</summary>
        private bool NoPlanNoTarget(int skip)
        {
            if ((DateTime.UtcNow - noTargetLogged).TotalSeconds > 20)
            {
                noTargetLogged = DateTime.UtcNow;
                Log.EventWriter("No plan: no not-worked pass inside the field on the " + (isTurnLeft ? "left" : "right")
                    + " (skip " + skip + ", up to 5 either way) - no turn");
            }
            ResetCreatedYouTurn();
            return false;
        }

        /// <summary>Spacing to the next row the way GetUTurnDepth works it out (tool width less overlap, skips, offset).</summary>
        public double SketchSpacing()
        {
            double o = Math.Abs((mf.tool.width - mf.tool.overlap) * rowSkipsWidth) + Math.Abs(mf.tool.offset * 2.0);
            return Math.Max(1.0, o);
        }

        /// <summary>
        /// The U or the K for the picture: built like BuildRigidUTurn / BuildRigidKTurn for a straight limit line square
        /// to the row, right turn, at the planning speed, with the given radii (the panel's values, never tighter than
        /// the tractor allows, as PlanRadii) and side offset; without the run past the row a pulled implement gets.
        /// The K as the driver drives it: the exit to just past the end of its arc, the reverse to KRevPastStop
        /// behind the start of part 2, then part 2.
        /// </summary>
        public TurnSketch SketchTurn(bool isK, double wishOut, double wishIn, double offset)
        {
            double floor = MinTurnRadius() / turnCurvReserve;
            double rOut = Math.Max(1.0, Math.Max(wishOut, floor)), rIn = Math.Max(1.0, Math.Max(wishIn, floor));
            double kOut = 1.0 / rOut, kIn = 1.0 / rIn, kT = Math.Max(kOut, kIn);
            double speed = turnPlanSpeed / 3.6, sigma = TurnSigma(speed);
            double o = SketchSpacing();
            const double ds = 0.2, h = Math.PI / 2;
            var sk = new TurnSketch { Spacing = o };

            if (!isK)
            {
                // BuildRigidUTurn.MakeSegs with the connector square to the row
                double eT = o + offset;
                var segs = new List<CurvSeg> { SegLine(2.6) };
                CurvSeg entryTurn;
                double w2 = CurvEndX(new[] { SegTurn(h, 1, kOut), SegTurn(h, 1, kIn) }, sigma);
                if (eT >= w2)
                {
                    segs.Add(SegTurn(h, 1, kOut));
                    if (eT - w2 > 0.05) segs.Add(SegLine(eT - w2));
                    entryTurn = SegTurn(h, 1, kIn);
                }
                else
                {
                    double wTight = CurvEndX(new[] { SegDip(Math.PI, 1, kT, kT) }, sigma);
                    double kDip = kT;
                    if (eT > wTight + 0.01)
                    {
                        double lo = 0, hi = kT;
                        for (int i = 0; i < 30; i++)
                        {
                            double mid = (lo + hi) / 2;
                            if (CurvEndX(new[] { SegDip(Math.PI, 1, kT, mid) }, sigma) > eT) lo = mid; else hi = mid;
                        }
                        kDip = (lo + hi) / 2;
                    }
                    entryTurn = SegDip(Math.PI, 1, kT, kDip);
                    double wDip = CurvEndX(new[] { entryTurn }, sigma);
                    if (eT > wDip + 0.01 && Math.Abs(kOut - kIn) > 1e-6)
                    {
                        CurvSeg[] Two(double s) => new[] { SegTurn(h, 1, kT + s * (kOut - kT)), SegTurn(Math.PI - h, 1, kT + s * (kIn - kT)) };
                        double lo = 0, hi = 1;
                        for (int i = 0; i < 30; i++)
                        {
                            double mid = (lo + hi) / 2;
                            if (CurvEndX(Two(mid), sigma) < eT) lo = mid; else hi = mid;
                        }
                        CurvSeg[] two = Two((lo + hi) / 2);
                        if (CurvEndX(two, sigma) > wDip)
                        {
                            segs.Add(two[0]);
                            entryTurn = two[1];
                            wDip = CurvEndX(two, sigma);
                        }
                    }
                    eT = wDip;
                }
                segs.AddRange(EntryOntoRow(entryTurn, eT - o, sigma, speed, out _, out _));
                sk.Fwd1 = BuildCurvPath(segs, sigma, ds, null);
            }
            else
            {
                // BuildRigidKTurn with the connector square to the row (along +x)
                List<vec2> exitPath = BuildCurvPath(new[] { SegLine(2.6), SegTurn(h, 1, kOut) }, sigma, ds, null);
                vec2 p1 = exitPath[exitPath.Count - 1];
                List<vec2> plain = BuildCurvPath(new[] { SegTurn(h, 1, kIn) }, sigma, ds, null);
                double plainX = plain[plain.Count - 1].northing;
                List<vec2> e = BuildCurvPath(EntryOntoRow(SegTurn(h, 1, kIn), offset, sigma, speed, out _, out _), sigma, ds, null);
                double entryS = o + offset - plainX - p1.easting;
                double sx = p1.easting + entryS, sy = p1.northing;
                var entry = new List<vec2>(e.Count);
                for (int i = 0; i < e.Count; i++) entry.Add(new vec2(sx + e[i].northing, sy - e[i].easting));

                sk.Fwd1.AddRange(exitPath);
                if (entryS >= 0.05)
                {
                    // fits forward: along the connector to the entry, the entry - one pass
                    int n = Math.Max(1, (int)Math.Round(entryS / ds));
                    for (int i = 1; i < n; i++) sk.Fwd1.Add(new vec2(p1.easting + (entryS * i / n), sy));
                    sk.Fwd1.AddRange(entry);
                }
                else
                {
                    const double revE = 1.5, stopRun = 1.0;   // part 2 starts 1.5 m behind the entry; ~1 m to stop after the cue
                    double xStop = p1.easting + stopRun, xBack = sx - revE - KRevPastStop;
                    int nf = (int)Math.Round(stopRun / ds);
                    for (int i = 1; i <= nf; i++) sk.Fwd1.Add(new vec2(p1.easting + (stopRun * i / nf), sy));
                    int nr = Math.Max(2, (int)Math.Round((xStop - xBack) / ds));
                    for (int i = 0; i <= nr; i++) sk.Rev.Add(new vec2(xStop - ((xStop - xBack) * i / nr), sy));
                    int nb = Math.Max(1, (int)Math.Round((sx - xBack) / ds));
                    for (int i = 0; i < nb; i++) sk.Fwd2.Add(new vec2(xBack + ((sx - xBack) * i / nb), sy));
                    sk.Fwd2.AddRange(entry);
                }
            }

            double top = double.MinValue;
            foreach (List<vec2> l in new[] { sk.Fwd1, sk.Rev, sk.Fwd2 })
                for (int i = 0; i < l.Count; i++) top = Math.Max(top, l[i].northing);
            sk.Limit = top + 0.2;
            return sk;
        }

        /// <summary>Lateral offset of the entry for this turn side (+ = beyond the new row, - = inside it).</summary>
        public double UOffsetForSide(bool left)
        {
            var t = Properties.ToolSettings.Default;
            if (!left || t.setTurn_U_overshootLeft <= -900) return t.setTurn_U_overshootDist;
            return t.setTurn_U_overshootLeft;
        }

        /// <summary>
        /// Heading of the connector between the exit and the entry turn: along the limit line (a
        /// headland that is not square to the rows), from the two circles fitted under it.
        /// </summary>
        private static double ConnectorHeading(List<vec2> eff, double Rout, double Rin, double cx3)
        {
            double htgt = glm.PIBy2;
            double cx1 = Rout;
            double y1 = FitCircleY(eff, cx1, Rout, 0.5);
            double y3 = FitCircleY(eff, cx3, Rin, 0.5);
            if (y1 != double.MaxValue && y3 != double.MaxValue)
            {
                double dvx = cx3 - cx1, dvy = y3 - y1, D = Math.Sqrt(dvx * dvx + dvy * dvy);
                if (D > Math.Abs(Rout - Rin) + 1e-6)
                {
                    double k = (Rout - Rin) / D, s = Math.Sqrt(Math.Max(0, 1 - k * k));
                    double dpx = -dvy / D, dpy = dvx / D;
                    double nAx = dvx / D * k + dpx * s, nAy = dvy / D * k + dpy * s;
                    double nBx = dvx / D * k - dpx * s, nBy = dvy / D * k - dpy * s;
                    double nx = nAy > nBy ? nAx : nBx, ny = nAy > nBy ? nAy : nBy;
                    double hh = Math.Atan2((cx3 + nx * Rin) - (cx1 + nx * Rout), (y3 + ny * Rin) - (y1 + ny * Rout));
                    if (Math.Sin(hh) > 0.64) htgt = hh;   // within ~50 deg of square, else level
                }
            }
            return htgt;
        }

        /// <summary>
        /// A pulled implement only comes onto the row some metres after the tractor does; sent past
        /// the row first, it is pulled across sooner. pathFor(extra) gives the entry for one amount
        /// past the row; the implement is followed along it (hitch behind the rear axle + drawbar,
        /// lined up behind the start) and the amount that puts it on the row (point + heading) for
        /// good the earliest wins. 0 for anything that is not pulled.
        /// </summary>
        private double FindTrailExtra(Func<double, List<vec2>> pathFor, double rowE, double rowN, double rowHead)
        {
            if (!mf.tool.isToolTrailing || mf.tool.isToolTBT) return 0;
            double hitch = Math.Abs(mf.tool.hitchLength), bar = Math.Abs(mf.tool.trailingHitchLength);
            if (bar <= 0.5) return 0;
            double nx = Math.Cos(rowHead), ny = -Math.Sin(rowHead);
            double best = double.MaxValue, extra = 0;
            for (double tryExtra = 0; tryExtra <= 3.001; tryExtra += 0.25)
            {
                List<vec2> tp = pathFor(tryExtra);
                if (tp == null || tp.Count < 4) continue;
                double sx = tp[1].easting - tp[0].easting, sy = tp[1].northing - tp[0].northing;
                double sl = Math.Sqrt(sx * sx + sy * sy);
                if (sl < 1e-6) continue;
                double ix = tp[0].easting - (hitch + bar) * sx / sl, iy = tp[0].northing - (hitch + bar) * sy / sl;
                double settle = 0, run = 0;
                for (int i = 1; i < tp.Count; i++)
                {
                    double hx = tp[i].easting - tp[i - 1].easting, hy = tp[i].northing - tp[i - 1].northing;
                    double hl = Math.Sqrt(hx * hx + hy * hy);
                    if (hl < 1e-6) continue;
                    run += hl;
                    double qx = tp[i].easting - hitch * hx / hl, qy = tp[i].northing - hitch * hy / hl;   // hitch point
                    double ddx = qx - ix, ddy = qy - iy, dl = Math.Sqrt(ddx * ddx + ddy * ddy);
                    if (dl > 1e-6) { ix = qx - bar * ddx / dl; iy = qy - bar * ddy / dl; }
                    if (Math.Abs(((ix - rowE) * nx) + ((iy - rowN) * ny)) > 0.05) settle = run;
                }
                if (settle >= run - 0.3) continue;                 // never settled inside this path
                if (settle < best - 0.1) { best = settle; extra = tryExtra; }
            }
            return extra;
        }

        /// <summary>
        /// Rigid U-turn: exit turn, connector along the limit line, entry turn - each with curvature
        /// transitions - pushed up under the effective limit line. The end lies on the new row,
        /// parallel to it: an offset entry returns to the row over an S, then a short straight.
        /// No room for the transitions: the turn goes wide by what is missing (automatic overshoot).
        /// </summary>
        private bool BuildRigidUTurn(vec3 rowPt, double head, double turnOffset)
        {
            double o = Math.Abs(turnOffset);
            if (o < 1.0) { FailCreate(); return false; }

            SetTurnFrame(rowPt, head);
            if (!TryGetLocalEff(head, out List<vec2> eff)) { FailCreate(); return false; }

            PlanRadii(out double Rout, out double Rin);
            double kOut = 1.0 / Rout, kIn = 1.0 / Rin, kT = Math.Max(kOut, kIn);
            // built for the speed turns are driven at, not the working speed the tractor arrives with:
            // the 6 km/h the "does a U fit" answer assumes
            double speed = Math.Max(turnPlanSpeed, Math.Min(6.0, Math.Abs(mf.avgSpeed))) / 3.6;
            double sigma = TurnSigma(speed);
            const double ds = 0.2;

            double asked = UOffsetForSide(isTurnLeft);

            // heading of the connector between the two turns: along the limit line (a headland that
            // is not square to the rows), taken from the two circles fitted under it as before
            double htgt = ConnectorHeading(eff, Rout, Rin, Math.Max(Rout + 0.5, o + asked - Rin));

            // the turn for one aim point (eT = where the entry turn ends, lateral): segments, and what they did
            double w0 = 0;
            List<CurvSeg> MakeSegs(double eT, out int entrySeg, out int tailSeg, out double dOff, out double gam)
            {
                var segs = new List<CurvSeg>(8);
                entrySeg = -1;
                CurvSeg entryTurn;
                segs.Add(SegLine(2.6));
                w0 = CurvEndX(new[] { SegTurn(Math.PI, 1, kT) }, sigma);
                double w2 = CurvEndX(new[] { SegTurn(htgt, 1, kOut), SegTurn(Math.PI - htgt, 1, kIn) }, sigma);
                if (eT >= w2)
                {
                    segs.Add(SegTurn(htgt, 1, kOut));
                    double c = (eT - w2) / Math.Sin(htgt);
                    if (c > 0.05) segs.Add(SegLine(c));
                    entrySeg = segs.Count;
                    entryTurn = SegTurn(Math.PI - htgt, 1, kIn);
                }
                else
                {
                    // one continuous turn. Wider than its tightest form: both ends stay at the full planned
                    // lock and only the middle eases off - that keeps the turn shallow (least room used)
                    double wTight = CurvEndX(new[] { SegDip(Math.PI, 1, kT, kT) }, sigma);
                    double kDip = kT;
                    if (eT > wTight + 0.01)
                    {
                        double lo = 0, hi = kT;
                        for (int i = 0; i < 30; i++)
                        {
                            double mid = (lo + hi) / 2;
                            if (CurvEndX(new[] { SegDip(Math.PI, 1, kT, mid) }, sigma) > eT) lo = mid; else hi = mid;
                        }
                        kDip = (lo + hi) / 2;
                    }
                    entryTurn = SegDip(Math.PI, 1, kT, kDip);
                    double wDip = CurvEndX(new[] { SegDip(Math.PI, 1, kT, kDip) }, sigma);
                    // user 17.11.: wider than the widest continuous turn but narrower than the two turns at
                    // their own radii - two turns whose curvature eases from the tighter one towards their
                    // own, so the width grows on without a gap (the offset used to get lost here)
                    if (eT > wDip + 0.01 && Math.Abs(kOut - kIn) > 1e-6)
                    {
                        CurvSeg[] Two(double s) => new[] { SegTurn(htgt, 1, kT + s * (kOut - kT)), SegTurn(Math.PI - htgt, 1, kT + s * (kIn - kT)) };
                        double lo = 0, hi = 1;
                        for (int i = 0; i < 30; i++)
                        {
                            double mid = (lo + hi) / 2;
                            if (CurvEndX(Two(mid), sigma) < eT) lo = mid; else hi = mid;
                        }
                        CurvSeg[] two = Two((lo + hi) / 2);
                        if (CurvEndX(two, sigma) > wDip)
                        {
                            segs.Add(two[0]);
                            entrySeg = segs.Count;
                            entryTurn = two[1];
                            wDip = CurvEndX(two, sigma);
                        }
                    }
                    eT = wDip;   // where it really ends (no room -> wider)
                }

                // back onto the row from wherever the entry was aimed, parallel at the end
                int entryAt = segs.Count;
                dOff = eT - o;
                segs.AddRange(EntryOntoRow(entryTurn, dOff, sigma, speed, out gam, out int tIdx));
                tailSeg = entryAt + tIdx;
                return segs;
            }

            // A pulled implement only comes onto the row some metres after the tractor does. If the
            // tractor first runs past the row and comes back, the implement is pulled across sooner.
            // How far past is tried out on the implement's own track (hitch behind the rear axle +
            // drawbar): the amount that puts the implement on the row for good the earliest wins.
            double extra = 0;
            if (mf.tool.isToolTrailing && !mf.tool.isToolTBT)
            {
                double hitch = Math.Abs(mf.tool.hitchLength), bar = Math.Abs(mf.tool.trailingHitchLength);
                if (bar > 0.5)
                {
                    double best = double.MaxValue;
                    for (double tryExtra = 0; tryExtra <= 3.001; tryExtra += 0.25)
                    {
                        //user 17.11.: tried on the geometry alone - the typed / learned offset goes on top and is
                        //never taken back by this (it used to look for the total and undo every offset change)
                        List<vec2> tp = BuildCurvPath(MakeSegs(o + tryExtra, out _, out _, out _, out _), sigma, 0.25, null);
                        double ix = 0, iy = -(hitch + bar), settle = 0, run = 0;
                        for (int i = 1; i < tp.Count; i++)
                        {
                            double hx = tp[i].easting - tp[i - 1].easting, hy = tp[i].northing - tp[i - 1].northing;
                            double hl = Math.Sqrt(hx * hx + hy * hy);
                            if (hl < 1e-6) continue;
                            run += hl;
                            double qx = tp[i].easting - hitch * hx / hl, qy = tp[i].northing - hitch * hy / hl;   // hitch point
                            double ddx = qx - ix, ddy = qy - iy, dl = Math.Sqrt(ddx * ddx + ddy * ddy);
                            if (dl > 1e-6) { ix = qx - bar * ddx / dl; iy = qy - bar * ddy / dl; }
                            if (Math.Abs(ix - o) > 0.05) settle = run;
                        }
                        if (settle >= run - 0.3) continue;                 // never settled inside this path
                        if (settle < best - 0.1) { best = settle; extra = tryExtra; }
                    }
                }
            }

            List<CurvSeg> uSegs = MakeSegs(o + asked + extra, out int uEntry, out int uTail, out double uOff, out double uGam);
            lastTrailExtra = extra;
            lastTurnKind = 'U';

            var marks = new List<int>(uSegs.Count);
            List<vec2> pl = BuildCurvPath(uSegs, sigma, ds, marks);

            // push the whole path up under the effective limit line (0.2 m kept for tracking error)
            double shift = double.MaxValue;
            for (int i = 0; i < pl.Count; i++)
                if (CrossTop(eff, pl[i].easting, out double yy)) shift = Math.Min(shift, yy - pl[i].northing);
            if (shift == double.MaxValue) { FailCreate(); return false; }
            shift -= 0.2;
            for (int i = 0; i < pl.Count; i++) pl[i] = new vec2(pl[i].easting, pl[i].northing + shift);

            SetLearnRow(o);
            lastOvershootAsked = asked;
            lastOvershootApplied = uOff;
            lastTailAngle = uGam * 180.0 / Math.PI;
            lastTailLen = (pl.Count - 1 - marks[uTail]) * ds;
            lastTurnWidthNeeded = w0;
            lastTransitionLen = kT / sigma;

            int redStart = (uOff > 0.05 && uEntry >= 0) ? marks[uEntry] : -1;   // overshoot -> entry draws red
            if (!FinishRigidPath(pl, redStart, null, -1, marks[uTail])) return false;
            FillTurnCurvature();
            return true;
        }

        /// <summary>Curvature at every ytList point from the change of heading between its two segments.</summary>
        private void FillTurnCurvature()
        {
            ytCurv.Clear();
            int n = ytList.Count;
            if (n < 5) return;
            var k = new double[n];
            for (int i = 1; i < n - 1; i++)
            {
                double dh = ytList[i].heading - ytList[i - 1].heading;
                while (dh > Math.PI) dh -= glm.twoPI;
                while (dh < -Math.PI) dh += glm.twoPI;
                //over the mean of the two segments around the point - one very short segment no
                //longer turns into a spike (K entry, 16.11.)
                double d = 0.5 * (glm.Distance(ytList[i], ytList[i - 1]) + glm.Distance(ytList[i + 1], ytList[i]));
                k[i] = d > 1e-3 ? dh / d : 0;
            }
            ytCurv.Add(0);
            for (int i = 1; i < n - 1; i++) ytCurv.Add((k[i - 1] + 2 * k[i] + k[i + 1]) / 4.0);
            ytCurv.Add(0);
            ytCurvE0 = ytList[0].easting; ytCurvN0 = ytList[0].northing;
        }

        /// <summary>true while ytList is still the path ytCurv was worked out for</summary>
        public bool HasTurnCurvature()
        {
            return ytCurv.Count == ytList.Count && ytList.Count > 4
                && ytList[0].easting == ytCurvE0 && ytList[0].northing == ytCurvN0;
        }

        /// <summary>
        /// Rigid K-turn (REQ 2026-11-16-1, user 16.11.: "the entry is the U's"): a U with a reverse in
        /// the middle. Exit turn onto the connector along the limit line (the U's exit radius), then -
        /// because a K is only built when the U does not fit - back along the connector to where the
        /// U's entry turn starts, and forward the U's own entry onto the row: its entry radius, its side
        /// offset (learned + the run past the row a pulled implement needs), the counter-turn and the
        /// straight. Part 1 = lead-in + exit + 15 m on along the connector (somewhere to stop), part 2 =
        /// 1.5 m behind the entry start + the entry. If the entry happens to fit forward, one path.
        /// </summary>
        private bool BuildRigidKTurn(vec3 rowPt, double head, double turnOffset)
        {
            double o = Math.Abs(turnOffset);
            if (o < 1.0) { FailCreate(); return false; }

            SetTurnFrame(rowPt, head);
            if (!TryGetLocalEff(head, out List<vec2> eff)) { FailCreate(); return false; }

            PlanRadii(out double Rout, out double Rin);
            double kOut = 1.0 / Rout, kIn = 1.0 / Rin;
            double speed = turnPlanSpeed / 3.6;
            double sigma = TurnSigma(speed);
            const double ds = 0.2, fwdE = 15.0, revE = 1.5;

            double asked = UOffsetForSide(isTurnLeft);
            double htgt = ConnectorHeading(eff, Rout, Rin, Math.Max(Rout + 0.5, o + asked - Rin));
            double dx = Math.Sin(htgt), dy = Math.Cos(htgt);              // along the connector
            double cH = Math.Cos(htgt), sH = Math.Sin(htgt);

            // exit: lead-in + exit turn, ends on the connector at P1
            List<vec2> exitPath = BuildCurvPath(new[] { SegLine(2.6), SegTurn(htgt, 1, kOut) }, sigma, ds, null);
            vec2 p1 = exitPath[exitPath.Count - 1];

            // the plain entry turn (no offset), in the connector's frame: where it ends sideways
            List<vec2> plain = BuildCurvPath(new[] { SegTurn(Math.PI - htgt, 1, kIn) }, sigma, ds, null);
            double plainX = (cH * plain[plain.Count - 1].easting) + (sH * plain[plain.Count - 1].northing);

            // the entry for one side offset: from 1.5 m behind its start on the connector, local coordinates
            int entryTail = -1;
            double entryGam = 0, entryS = 0;
            List<vec2> EntryFor(double eOff, double step)
            {
                List<CurvSeg> segs = EntryOntoRow(SegTurn(Math.PI - htgt, 1, kIn), eOff, sigma, speed, out double g, out int tIdx);
                var marks = new List<int>();
                List<vec2> e = BuildCurvPath(segs, sigma, step, marks);
                entryGam = g;
                // the plain turn ends off beyond the row: its start sits where that works out
                entryS = Math.Abs(dx) > 0.05 ? (o + eOff - plainX - p1.easting) / dx : 0;
                double sx = p1.easting + (dx * entryS), sy = p1.northing + (dy * entryS);
                var lst = new List<vec2>(e.Count + 16);
                double rx = sx - (dx * revE), ry = sy - (dy * revE);
                int nr = Math.Max(2, (int)Math.Round(revE / step));
                for (int i = 0; i < nr; i++) lst.Add(new vec2(rx + (dx * revE * i / nr), ry + (dy * revE * i / nr)));
                int at = lst.Count;
                for (int i = 0; i < e.Count; i++)
                    lst.Add(new vec2(sx + (cH * e[i].easting) + (sH * e[i].northing), sy - (sH * e[i].easting) + (cH * e[i].northing)));
                entryTail = at + marks[tIdx];
                return lst;
            }

            // a pulled implement: how far past the row it has to be sent, tried out on the entry itself
            //user 17.11.: on the geometry alone, the offset goes on top (never undone by this)
            double extra = FindTrailExtra(x => EntryFor(x, 0.25), o, 0, Math.PI);
            double off = asked + extra;
            List<vec2> entry = EntryFor(off, ds);
            int tailIdx = entryTail;
            bool split = entryS < 0.05;

            var pl = new List<vec2>(exitPath);
            List<vec2> p2 = null;
            int tailStart = -1, p2Tail = -1;
            if (!split)
            {
                // fits forward after all: connector up to the entry, the entry - one path
                int skip = (int)Math.Round(revE / ds);
                vec2 sPt = entry[skip];
                double gapLen = Math.Sqrt(((sPt.easting - p1.easting) * (sPt.easting - p1.easting)) + ((sPt.northing - p1.northing) * (sPt.northing - p1.northing)));
                int ng = (int)Math.Round(gapLen / ds);
                for (int i = 1; i < ng; i++) pl.Add(new vec2(p1.easting + ((sPt.easting - p1.easting) * i / ng), p1.northing + ((sPt.northing - p1.northing) * i / ng)));
                int entryAt = pl.Count;
                for (int i = skip; i < entry.Count; i++) pl.Add(entry[i]);
                tailStart = entryAt + tailIdx - skip;
            }
            else
            {
                int nf = (int)Math.Round(fwdE / ds);
                for (int i = 1; i <= nf; i++) pl.Add(new vec2(p1.easting + (dx * fwdE * i / nf), p1.northing + (dy * fwdE * i / nf)));
                p2 = entry;
                p2Tail = tailIdx;
            }

            // the whole maneuver up under the effective limit line (0.2 m kept for tracking error)
            double shift = double.MaxValue;
            foreach (var lst in new[] { pl, p2 })
            {
                if (lst == null) continue;
                for (int i = 0; i < lst.Count; i++)
                    if (CrossTop(eff, lst[i].easting, out double yy)) shift = Math.Min(shift, yy - lst[i].northing);
            }
            if (shift == double.MaxValue) { FailCreate(); return false; }
            shift -= 0.2;
            for (int i = 0; i < pl.Count; i++) pl[i] = new vec2(pl[i].easting, pl[i].northing + shift);
            if (p2 != null) for (int i = 0; i < p2.Count; i++) p2[i] = new vec2(p2[i].easting, p2[i].northing + shift);

            SetLearnRow(o);
            lastOvershootAsked = asked;
            lastOvershootApplied = off;
            lastTrailExtra = extra;
            lastTailAngle = entryGam * 180.0 / Math.PI;
            lastTailLen = ((split ? p2.Count : pl.Count) - 1 - (split ? p2Tail : tailStart)) * ds;
            lastTurnWidthNeeded = UTurnMinWidth(turnPlanSpeed);
            lastTransitionLen = Math.Max(kOut, kIn) / sigma;
            lastTurnKind = 'K';

            //no red index: in a K's last part it would end the turn where the entry crosses the row
            if (!FinishRigidPath(pl, -1, p2, -1, tailStart)) return false;
            part2TailStart = p2Tail;
            FillTurnCurvature();
            return true;
        }

        private List<vec3> MoveABTurnInsideTurnLine(List<vec3> uTurnList, double head)
        {
            //step 1 make array out of the list so that we can modify the position
            double cosHead = Math.Cos(head);
            double sinHead = Math.Sin(head);
            int cnt = uTurnList.Count;
            vec3[] arr2 = new vec3[cnt];
            uTurnList.CopyTo(arr2);
            uTurnList.Clear();

            semiCircleIndex = -1;
            //step 2 move the turn inside with steps of 1 meter
            bool pointOutOfBnd = true;
            int j = 0;
            int stopIfWayOut = 0;
            while (pointOutOfBnd)
            {
                stopIfWayOut++;
                pointOutOfBnd = false;
                mf.distancePivotToTurnLine = glm.DistanceSquared(arr2[0], mf.pivotAxlePos);

                for (int i = 0; i < cnt; i++)
                {
                    arr2[i].easting -= (sinHead);
                    arr2[i].northing -= (cosHead);
                }

                for (; j < cnt; j += 1)
                {
                    if (!IsPointAllowedForTurn(arr2[j]))
                    {
                        pointOutOfBnd = true;
                        if (j > 0) j--;
                        break;
                    }
                }

                if (stopIfWayOut == 1000 || (mf.distancePivotToTurnLine < 6))
                {
                    //for some reason it doesn't go inside boundary, return empty list
                    return uTurnList;
                }
            }

            //step 5, we ar now inside turnfence by 0-0.1 meters, move the turn forward until it hits the turnfence in steps of 0.05 meters
            while (!pointOutOfBnd)
            {

                for (int i = 0; i < cnt; i++)
                {
                    arr2[i].easting += (sinHead * 0.1);
                    arr2[i].northing += (cosHead * 0.1);
                }

                for (int a = 0; a < cnt; a++)
                {
                    if (!IsPointAllowedForTurn(arr2[a]))
                    {
                        semiCircleIndex = a;
                        uTurnList.AddRange(arr2);
                        return uTurnList;
                    }
                }
            }

            //if empty - no creation.
            return uTurnList;

            //step 6, we have now placed the turn, so send it back in a list

        }

        public void FindClosestTurnPoint(vec3 fromPt)
        {
            double eP = fromPt.easting;
            double nP = fromPt.northing;
            double eAB, nAB;
            turnClosestList?.Clear();

            CClose cClose;

            if (mf.ABLine.isHeadingSameWay)
            {
                eAB = mf.ABLine.currentLinePtB.easting;
                nAB = mf.ABLine.currentLinePtB.northing;
            }
            else
            {
                eAB = mf.ABLine.currentLinePtA.easting;
                nAB = mf.ABLine.currentLinePtA.northing;
            }

            turnClosestList.Clear();

            for (int j = 0; j < mf.bnd.bndList.Count; j++)
            {
                for (int i = 0; i < mf.bnd.bndList[j].turnLine.Count - 1; i++)
                {
                    int res = GetLineIntersection(
                        mf.bnd.bndList[j].turnLine[i].easting,
                        mf.bnd.bndList[j].turnLine[i].northing,
                        mf.bnd.bndList[j].turnLine[i + 1].easting,
                        mf.bnd.bndList[j].turnLine[i + 1].northing,
                        eP, nP, eAB, nAB, ref iE, ref iN
                    );

                    if (res == 1)
                    {
                        cClose = new CClose();
                        cClose.closePt.easting = iE;
                        cClose.closePt.northing = iN;

                        double hed = Math.Atan2(mf.bnd.bndList[j].turnLine[i + 1].easting - mf.bnd.bndList[j].turnLine[i].easting,
                            mf.bnd.bndList[j].turnLine[i + 1].northing - mf.bnd.bndList[j].turnLine[i].northing);
                        if (hed < 0) hed += glm.twoPI;
                        cClose.closePt.heading = hed;
                        cClose.turnLineNum = j;
                        cClose.turnLineIndex = i;

                        turnClosestList.Add(new CClose(cClose));
                    }
                }
            }

            //determine closest point
            double minDistance = double.MaxValue;

            if (turnClosestList.Count > 0)
            {
                for (int i = 0; i < turnClosestList.Count; i++)
                {
                    double dist = (((fromPt.easting - turnClosestList[i].closePt.easting) * (fromPt.easting - turnClosestList[i].closePt.easting))
                                    + ((fromPt.northing - turnClosestList[i].closePt.northing) * (fromPt.northing - turnClosestList[i].closePt.northing)));

                    if (minDistance >= dist)
                    {

                        minDistance = dist;
                        closestTurnPt = new CClose(turnClosestList[i]);
                    }
                }
            }
        }
        #endregion

        #region FindTurnPoint

        public bool FindCurveOutTurnPoint(CABCurve thisCurve, ref List<vec3> nextCurve, CClose inPt, bool isTurnLineSameWay)
        {
            int a = isTurnLineSameWay ? 1 : -1;

            int turnLineIndex = inPt.turnLineIndex;
            int turnLineNum = inPt.turnLineNum;
            int stopTurnLineIndex = inPt.turnLineIndex - a;
            if (stopTurnLineIndex < 0) stopTurnLineIndex = mf.bnd.bndList[turnLineNum].turnLine.Count - 3;
            if (stopTurnLineIndex > mf.bnd.bndList[turnLineNum].turnLine.Count - 1) turnLineIndex = 3;


            for (; turnLineIndex != stopTurnLineIndex; turnLineIndex += a)
            {
                if (turnLineIndex < 0) turnLineIndex = mf.bnd.bndList[turnLineNum].turnLine.Count - 2; //AAA could be less than 0???
                if (turnLineIndex > mf.bnd.bndList[turnLineNum].turnLine.Count - 2) turnLineIndex = 0;

                for (int i = 0; i < nextCurve.Count - 2; i++)
                {
                    int res = GetLineIntersection(
                                    mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex].easting,
                                    mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex].northing,
                                    mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex + 1].easting,
                                    mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex + 1].northing,

                                    nextCurve[i].easting,
                                    nextCurve[i].northing,
                                    nextCurve[i + 1].easting,
                                    nextCurve[i + 1].northing,
                                     ref iE, ref iN);
                    if (res == 1)
                    {
                        closestTurnPt = new CClose();
                        closestTurnPt.closePt.easting = iE;
                        closestTurnPt.closePt.northing = iN;
                        closestTurnPt.closePt.heading = nextCurve[i].heading;
                        closestTurnPt.turnLineIndex = turnLineIndex;
                        closestTurnPt.curveIndex = i;
                        closestTurnPt.turnLineHeading = mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex].heading;
                        closestTurnPt.turnLineNum = turnLineNum;
                        return true;
                    }
                }

                for (int i = 0; i < thisCurve.curList.Count - 2; i++)
                {
                    int res = GetLineIntersection(
                                    mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex].easting,
                                    mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex].northing,
                                    mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex + 1].easting,
                                    mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex + 1].northing,

                                    thisCurve.curList[i].easting,
                                    thisCurve.curList[i].northing,
                                    thisCurve.curList[i + 1].easting,
                                    thisCurve.curList[i + 1].northing,

                                     ref iE, ref iN);
                    if (res == 1)
                    {
                        if ((i < inPt.curveIndex && thisCurve.isHeadingSameWay) || (i > inPt.curveIndex && !thisCurve.isHeadingSameWay))
                        {
                            return false; //hitting the curve behind us
                        }
                        else if (i == inPt.curveIndex)
                        {
                            //do nothing hitting the curve at the same place as in
                        }
                        else
                        {
                            closestTurnPt = new CClose();
                            closestTurnPt.closePt.easting = iE;
                            closestTurnPt.closePt.northing = iN;
                            closestTurnPt.closePt.heading = thisCurve.curList[i].heading; //ändrad nyss till this curve
                            closestTurnPt.turnLineIndex = turnLineIndex;
                            closestTurnPt.curveIndex = i;
                            closestTurnPt.turnLineHeading = mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex].heading;
                            closestTurnPt.turnLineNum = turnLineNum;
                            isOutSameCurve = true;
                            nextCurve = thisCurve.curList;//???? already created the line so why change it
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        public bool FindABOutTurnPoint(CABLine thisCurve, ref List<vec3> nextCurve, CClose inPt, bool isTurnLineSameWay)
        {
            int a = isTurnLineSameWay ? 1 : -1;

            int turnLineIndex = inPt.turnLineIndex;
            int turnLineNum = inPt.turnLineNum;
            int stopTurnLineIndex = inPt.turnLineIndex - a;
            if (stopTurnLineIndex < 0) stopTurnLineIndex = mf.bnd.bndList[turnLineNum].turnLine.Count - 3;
            if (stopTurnLineIndex > mf.bnd.bndList[turnLineNum].turnLine.Count - 1) turnLineIndex = 3;


            for (; turnLineIndex != stopTurnLineIndex; turnLineIndex += a)
            {
                if (turnLineIndex < 0) turnLineIndex = mf.bnd.bndList[turnLineNum].turnLine.Count - 2;
                if (turnLineIndex > mf.bnd.bndList[turnLineNum].turnLine.Count - 2) turnLineIndex = 0;

                if (nextCurve.Count > 1)
                {
                    int res = GetLineIntersection(
                                    mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex].easting,
                                    mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex].northing,
                                    mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex + 1].easting,
                                    mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex + 1].northing,

                                    nextCurve[0].easting,
                                    nextCurve[0].northing,
                                    nextCurve[1].easting,
                                    nextCurve[1].northing,
                                     ref iE, ref iN);
                    if (res == 1)
                    {
                        closestTurnPt = new CClose();
                        closestTurnPt.closePt.easting = iE;
                        closestTurnPt.closePt.northing = iN;
                        closestTurnPt.closePt.heading = thisCurve.abHeading;
                        closestTurnPt.turnLineIndex = turnLineIndex;
                        closestTurnPt.curveIndex = -1;
                        closestTurnPt.turnLineHeading = mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex].heading;
                        closestTurnPt.turnLineNum = turnLineNum;
                        return true;
                    }
                }



                int res2 = GetLineIntersection(
                                mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex].easting,
                                mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex].northing,
                                mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex + 1].easting,
                                mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex + 1].northing,

                                thisCurve.currentLinePtA.easting,
                                thisCurve.currentLinePtA.northing,
                                thisCurve.currentLinePtB.easting,
                                thisCurve.currentLinePtB.northing,

                                 ref iE, ref iN);
                if (res2 == 1)
                {
                    double hed;
                    if (mf.ABLine.isHeadingSameWay) hed = Math.Atan2(mf.ABLine.rEastAB - iE, mf.ABLine.rNorthAB - iN);
                    else hed = Math.Atan2(iE - mf.ABLine.rEastAB, iN - mf.ABLine.rNorthAB);
                    if (hed < 0) hed += glm.twoPI;
                    hed = Math.Round(hed, 3);
                    double hedAB = Math.Round(thisCurve.abHeading, 3);

                    if (hed == hedAB)
                    {
                        return false; //hitting the curve behind us
                    }
                    else if (turnLineIndex == inPt.turnLineIndex)
                    {
                        //do nothing hitting the curve at the same place as in
                    }
                    else
                    {
                        closestTurnPt = new CClose();
                        closestTurnPt.closePt.easting = iE;
                        closestTurnPt.closePt.northing = iN;
                        closestTurnPt.closePt.heading = thisCurve.abHeading;
                        closestTurnPt.turnLineIndex = turnLineIndex;
                        closestTurnPt.curveIndex = -1;
                        closestTurnPt.turnLineHeading = mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex].heading;
                        closestTurnPt.turnLineNum = turnLineNum;
                        isOutSameCurve = true;
                        return true;
                    }
                }

            }
            return false;
        }

        private bool FindInnerTurnPoints(vec3 fromPt, double inDirection, CClose refClosePt, bool isTurnLineSameWay)
        {
            double eP, nP;

            eP = fromPt.easting + Math.Sin(inDirection);
            nP = fromPt.northing + Math.Cos(inDirection);

            int a = isTurnLineSameWay ? 1 : -1;

            int turnLineIndex = refClosePt.turnLineIndex;
            int turnLineNum = refClosePt.turnLineNum;
            int stopTurnLineIndex = refClosePt.turnLineIndex - a;
            if (stopTurnLineIndex < 0) stopTurnLineIndex = mf.bnd.bndList[turnLineNum].turnLine.Count - 3;
            if (stopTurnLineIndex > mf.bnd.bndList[turnLineNum].turnLine.Count - 1) turnLineIndex = 3;


            for (; turnLineIndex != stopTurnLineIndex; turnLineIndex += a)
            {
                if (turnLineIndex < 0) turnLineIndex = mf.bnd.bndList[turnLineNum].turnLine.Count - 2;
                if (turnLineIndex > mf.bnd.bndList[turnLineNum].turnLine.Count - 2) turnLineIndex = 0;


                int res = GetLineIntersection(
                                mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex].easting,
                                mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex].northing,
                                mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex + 1].easting,
                                mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex + 1].northing,

                                fromPt.easting,
                                fromPt.northing, eP, nP, ref iE, ref iN);
                if (res == 1)
                {
                    closestTurnPt = new CClose();
                    closestTurnPt.closePt.easting = iE;
                    closestTurnPt.closePt.northing = iN;
                    closestTurnPt.closePt.heading = -1; //isnt needed but could be calculated
                    closestTurnPt.turnLineIndex = turnLineIndex;
                    closestTurnPt.curveIndex = -1;
                    closestTurnPt.turnLineHeading = mf.bnd.bndList[turnLineNum].turnLine[turnLineIndex].heading;
                    closestTurnPt.turnLineNum = turnLineNum;
                    return true;
                }

            }
            return false;
        }

        private bool FindCurveTurnPoint(CABCurve thisCurve, bool noIdea)
        {
            //AAA Is updated but not tested....
            //find closet AB Curve point that will cross and go out of bounds
            int Count = mf.curve.isHeadingSameWay ? 1 : -1;
            int turnNum = 99;
            int j;

            closestTurnPt = new CClose();

            if (mf.trk.idx < 0 || mf.trk.gArr.Count < mf.trk.idx) return true;
            CTrk track = mf.trk.gArr[mf.trk.idx];

            bool loop = track.mode == TrackMode.bndCurve || track.mode == TrackMode.waterPivot;

            for (j = thisCurve.currentLocationIndex; j > 0 && j < thisCurve.curList.Count; j += Count)
            {
                if (j < 0)
                {
                    if (loop)
                    {
                        loop = false;
                        j = thisCurve.curList.Count;
                        continue;
                    }
                    break;
                }
                else if (j >= thisCurve.curList.Count)
                {
                    if (loop)
                    {
                        loop = false;
                        j = -1;
                        continue;
                    }
                    break;
                }

                int turnIndex = mf.bnd.IsPointInsideTurnArea(thisCurve.curList[j]);
                if (turnIndex != 0)
                {
                    closestTurnPt.curveIndex = j - Count;
                    closestTurnPt.turnLineNum = turnIndex;
                    turnNum = turnIndex;
                    break;
                }
            }

            if (turnNum < 0) //uturn will be on outer boundary turn
            {
                closestTurnPt.turnLineNum = 0;
                turnNum = 0;
            }
            else if (turnNum == 99)
            {
                //curve does not cross a boundary - oops
                isTurnCreationNotCrossingError = true;
                return false;
            }

            if (closestTurnPt.curveIndex == -1)
            {
                isTurnCreationNotCrossingError = true;
                return false;
            }


            for (int i = 0; i < mf.bnd.bndList[turnNum].turnLine.Count - 1; i++)
            {
                int res = GetLineIntersection(
                        mf.bnd.bndList[turnNum].turnLine[i].easting,
                        mf.bnd.bndList[turnNum].turnLine[i].northing,
                        mf.bnd.bndList[turnNum].turnLine[i + 1].easting,
                        mf.bnd.bndList[turnNum].turnLine[i + 1].northing,

                        thisCurve.curList[closestTurnPt.curveIndex].easting,
                        thisCurve.curList[closestTurnPt.curveIndex].northing,
                        thisCurve.curList[closestTurnPt.curveIndex + Count].easting,
                        thisCurve.curList[closestTurnPt.curveIndex + Count].northing,

                         ref iE, ref iN);

                if (res == 1)
                {
                    closestTurnPt.closePt.easting = iE;
                    closestTurnPt.closePt.northing = iN;
                    if (noIdea)
                    {
                        double hed = Math.Atan2(mf.bnd.bndList[turnNum].turnLine[i + 1].easting - mf.bnd.bndList[turnNum].turnLine[i].easting,
                            mf.bnd.bndList[turnNum].turnLine[i + 1].northing - mf.bnd.bndList[turnNum].turnLine[i].northing);
                        if (hed < 0) hed += glm.twoPI;
                        closestTurnPt.closePt.heading = hed;
                        closestTurnPt.turnLineIndex = i;
                    }
                    else
                    {
                        closestTurnPt.closePt.heading = thisCurve.curList[closestTurnPt.curveIndex].heading;
                        closestTurnPt.turnLineIndex = i;
                        closestTurnPt.turnLineNum = turnNum;
                        closestTurnPt.turnLineHeading = mf.bnd.bndList[turnNum].turnLine[i].heading;
                        if (!thisCurve.isHeadingSameWay && closestTurnPt.curveIndex > 0) closestTurnPt.curveIndex--;
                    }
                    break;
                }
            }

            return closestTurnPt.turnLineIndex != -1 && closestTurnPt.curveIndex != -1;
        }

        private void FindABTurnPoint(vec3 fromPt)
        {
            double eP = fromPt.easting;
            double nP = fromPt.northing;
            double eAB, nAB;
            turnClosestList?.Clear();

            CClose cClose;

            if (mf.ABLine.isHeadingSameWay)
            {
                eAB = mf.ABLine.currentLinePtB.easting;
                nAB = mf.ABLine.currentLinePtB.northing;
            }
            else
            {
                eAB = mf.ABLine.currentLinePtA.easting;
                nAB = mf.ABLine.currentLinePtA.northing;
            }

            turnClosestList.Clear();

            for (int j = 0; j < mf.bnd.bndList.Count; j++)
            {
                for (int i = 0; i < mf.bnd.bndList[j].turnLine.Count - 1; i++)
                {
                    int res = GetLineIntersection(
                        mf.bnd.bndList[j].turnLine[i].easting,
                        mf.bnd.bndList[j].turnLine[i].northing,
                        mf.bnd.bndList[j].turnLine[i + 1].easting,
                        mf.bnd.bndList[j].turnLine[i + 1].northing,
                        eP, nP, eAB, nAB, ref iE, ref iN
                    );

                    if (res == 1)
                    {
                        cClose = new CClose();
                        cClose.closePt.easting = iE;
                        cClose.closePt.northing = iN;

                        double hed = Math.Atan2(mf.bnd.bndList[j].turnLine[i + 1].easting - mf.bnd.bndList[j].turnLine[i].easting,
                            mf.bnd.bndList[j].turnLine[i + 1].northing - mf.bnd.bndList[j].turnLine[i].northing);
                        if (hed < 0) hed += glm.twoPI;
                        cClose.closePt.heading = hed;
                        cClose.turnLineHeading = mf.bnd.bndList[j].turnLine[i].heading;
                        cClose.turnLineNum = j;
                        cClose.turnLineIndex = i;

                        turnClosestList.Add(new CClose(cClose));
                    }
                }
            }

            //determine closest point
            double minDistance = double.MaxValue;

            if (turnClosestList.Count > 0)
            {
                for (int i = 0; i < turnClosestList.Count; i++)
                {
                    double dist = (((fromPt.easting - turnClosestList[i].closePt.easting) * (fromPt.easting - turnClosestList[i].closePt.easting))
                                    + ((fromPt.northing - turnClosestList[i].closePt.northing) * (fromPt.northing - turnClosestList[i].closePt.northing)));

                    if (minDistance >= dist)
                    {

                        minDistance = dist;
                        closestTurnPt = new CClose(turnClosestList[i]);
                    }
                }
            }
        }

        #endregion

        #region SequenceLines

        private bool AddABSequenceLines()
        {
            double inhead = mf.ABLine.abHeading;
            if (!mf.ABLine.isHeadingSameWay) inhead += Math.PI;
            if (inhead > glm.twoPI) inhead -= glm.twoPI;

            double outhead = inhead;
            if (isOutSameCurve) outhead += Math.PI;
            if (outhead > glm.twoPI) outhead -= glm.twoPI;

            //how many points straight out - use youTurnStartOffset setting (value needs to be doubled for actual length)
            double lenny = youTurnStartOffset * 2.0;

            //turn limit lines: the LEAD-IN is where the maneuver "starts" (and where the turn
            //triggers). A long stock lead-in puts the start ~20 m back so you'd have to reverse
            //to it - shorten it to ~2 m of straight just before the arc, near the boundary.
            double lennyIn = mf.tnl.IsFeatureOn && pointSpacing > 0.001
                ? Math.Max(2.0, 2.0 / pointSpacing) : lenny;

            vec3 pt;
            for (int a = 0; a < lennyIn; a++)
            {
                pt.easting = ytList[0].easting - (Math.Sin(inhead) * pointSpacing);
                pt.northing = ytList[0].northing - (Math.Cos(inhead) * pointSpacing);
                pt.heading = inhead;
                ytList.Insert(0, pt);
            }

            int count = ytList.Count;

            //turn limit lines: short lead-OUT too, so the youturn ends ~2 m into the new row
            //(right at the line) and hands back to AB/curve guidance instead of driving a long
            //tail that keeps steering if the driver stops or backs up.
            double lennyOut = mf.tnl.IsFeatureOn && pointSpacing > 0.001
                ? Math.Max(2.0, 2.0 / pointSpacing) : lenny;

            for (int i = 0; i <= lennyOut; i++)
            {
                pt.easting = ytList[count - 1].easting - (Math.Sin(outhead) * i * pointSpacing);
                pt.northing = ytList[count - 1].northing - (Math.Cos(outhead) * i * pointSpacing);
                pt.heading = outhead;
                ytList.Add(pt);
            }

            double distancePivotToTurnLine;
            count = ytList.Count;
            for (int i = 0; i < count; i += 2)
            {
                distancePivotToTurnLine = glm.DistanceSquared(ytList[i], mf.pivotAxlePos);
                if (distancePivotToTurnLine > 3)
                {
                    isTurnCreationTooClose = false;
                }
                else
                {
                    //set the flag to Critical stop machine
                    FailCreate();
                    return false;
                }
            }

            return true;
        }

        //TODO: is for some reason making longer for omegaturn....
        private bool AddCurveSequenceLines()
        {
            //how many points striaght out - use youTurnStartOffset setting (value needs to be doubled for actual length)
            double lenny = youTurnStartOffset * 2.0;

            //turn limit lines: short lead-in so the turn starts just before the arc (see AddABSequenceLines)
            double lennyIn = mf.tnl.IsFeatureOn && pointSpacing > 0.001
                ? Math.Max(2.0, 2.0 / pointSpacing) : lenny;

            bool sameWay = mf.curve.isHeadingSameWay;
            int a = sameWay ? -1 : 1;

            for (int i = 0; i < lennyIn && i > -lennyIn; i += a)
            {
                ytList.Insert(0, new vec3(mf.curve.curList[inClosestTurnPt.curveIndex]));
                inClosestTurnPt.curveIndex += a;
                if (inClosestTurnPt.curveIndex < 2 || inClosestTurnPt.curveIndex > mf.curve.curList.Count - 3)
                {
                    FailCreate();
                    return false;
                }
            }
            if (isOutSameCurve) sameWay = !sameWay;
            a = sameWay ? -1 : 1;

            for (int i = 0; i < lennyIn && i > -lennyIn; i += a)
            {
                ytList.Add(new vec3(nextCurve[outClosestTurnPt.curveIndex]));
                outClosestTurnPt.curveIndex += a;
                if (outClosestTurnPt.curveIndex < 2 || outClosestTurnPt.curveIndex > mf.curve.curList.Count - 3)
                {
                    FailCreate();
                    return false;
                }
            }

            return true;
        }

        #endregion

        /// <summary>/// Calculates the crosing point between the two lines and returns the easting and northing in the reference vaiables
        /// returns 0 for no collision and 1 for collision /// </summary>
        public int GetLineIntersection(double p0x, double p0y, double p1x, double p1y,
                double p2x, double p2y, double p3x, double p3y, ref double iEast, ref double iNorth)
        {
            double s1x, s1y, s2x, s2y;
            s1x = p1x - p0x;
            s1y = p1y - p0y;

            s2x = p3x - p2x;
            s2y = p3y - p2y;

            double s, t;
            s = (-s1y * (p0x - p2x) + s1x * (p0y - p2y)) / (-s2x * s1y + s1x * s2y);

            if (s >= 0 && s <= 1)
            {
                //check oher side
                t = (s2x * (p0y - p2y) - s2y * (p0x - p2x)) / (-s2x * s1y + s1x * s2y);
                if (t >= 0 && t <= 1)
                {
                    // Collision detected
                    iEast = p0x + (t * s1x);
                    iNorth = p0y + (t * s1y);
                    return 1;
                }
            }

            return 0; // No collision
        }

        private List<vec3> MoveTurnInsideTurnLine(List<vec3> uTurnList, double head, bool deleteSecondHalf, bool invertHeading)
        {
            //step 1 make array out of the list so that we can modify the position
            double cosHead = Math.Cos(head);
            double sinHead = Math.Sin(head);
            int cnt = uTurnList.Count;
            vec3[] arr2 = new vec3[cnt];
            uTurnList.CopyTo(arr2);
            uTurnList.Clear();

            semiCircleIndex = -1;
            //step 2 move the turn inside with steps of 1 meter
            bool pointOutOfBnd = isOutOfBounds;
            int j = 0;
            int stopIfWayOut = 0;
            while (pointOutOfBnd)
            {
                stopIfWayOut++;
                pointOutOfBnd = false;
                mf.distancePivotToTurnLine = glm.Distance(arr2[0], mf.pivotAxlePos);

                for (int i = 0; i < cnt; i++)
                {
                    arr2[i].easting -= (sinHead);
                    arr2[i].northing -= (cosHead);
                }

                for (; j < cnt; j += 1)
                {
                    if (!IsPointAllowedForTurn(arr2[j]))
                    {
                        pointOutOfBnd = true;
                        if (j > 0) j--;
                        break;
                    }
                }

                if (stopIfWayOut == 1000 || (mf.distancePivotToTurnLine < 3))
                {
                    //for some reason it doesn't go inside boundary, return empty list
                    return uTurnList;
                }
            }

            //step 3, we ar now inside turnline, move the turn forward until it hits the turnfence in steps of 0.1 meters
            //safety cap on the forward travel: with a turn limit line the allowed region can
            //reach far (e.g. a line drawn near-parallel to travel), which would otherwise push
            //the turn far down the pass or loop forever. Stock hits the headland well within this.
            int fwdSteps = 0;
            while (!pointOutOfBnd)
            {
                if (++fwdSteps > 2000) return uTurnList; //~200 m: give up, upstream fails the turn
                for (int i = 0; i < cnt; i++)
                {
                    arr2[i].easting += (sinHead * 0.1);
                    arr2[i].northing += (cosHead * 0.1);
                }

                for (int a = 0; a < cnt; a++)
                {
                    if (!IsPointAllowedForTurn(arr2[a]))
                    {
                        semiCircleIndex = a;
                        pointOutOfBnd = true;
                        break;

                    }
                }
            }

            //step 4, Should we delete the points after the one that is outside? and where the points made in the wrong direction?
            for (int i = 0; i < cnt; i++)
            {
                if (i == semiCircleIndex && deleteSecondHalf)
                    break;
                if (invertHeading) arr2[i].heading += Math.PI;
                if (arr2[i].heading >= glm.twoPI) arr2[i].heading -= glm.twoPI;
                else if (arr2[i].heading < 0) arr2[i].heading += glm.twoPI;
                uTurnList.Add(arr2[i]);
            }

            //we have succesfully moved the turn inside
            isOutOfBounds = false;

            //if empty - no creation.
            return uTurnList;

        }

        public void SmoothYouTurn(int smPts)
        {
            //REQ 2026-11-16-1: the U with transitions is smooth by construction, and its curvature
            //list is tied to these exact points (the filter below drops the first and the last one -
            //build0041 lost the curvature steering that way). Leave it as built.
            if (HasTurnCurvature()) return;
            ytList = SmoothPathPoints(ytList, smPts);
        }

        /// <summary>
        /// Centre-weighted moving average over a path, headings recomputed on the smoothed
        /// line. The turn paths have always been built this way; the approach uses the same
        /// filter so a bend in the turn line, or the seam where the curve meets the entry arc,
        /// never shows up as a step (REQ 2026-08-16-2).
        /// </summary>
        private static List<vec3> SmoothPathPoints(List<vec3> src, int smPts)
        {
            int cnt = src.Count;
            if (cnt < smPts + 2) return src;

            //the temp array
            vec3[] arr = new vec3[cnt];

            //read the points before and after the setpoint
            for (int s = 0; s < smPts / 2; s++)
            {
                arr[s].easting = src[s].easting;
                arr[s].northing = src[s].northing;
                arr[s].heading = src[s].heading;
            }

            for (int s = cnt - (smPts / 2); s < cnt; s++)
            {
                arr[s].easting = src[s].easting;
                arr[s].northing = src[s].northing;
                arr[s].heading = src[s].heading;
            }

            //average them - center weighted average
            for (int i = smPts / 2; i < cnt - (smPts / 2); i++)
            {
                for (int j = -smPts / 2; j < smPts / 2; j++)
                {
                    arr[i].easting += src[j + i].easting;
                    arr[i].northing += src[j + i].northing;
                }
                arr[i].easting /= smPts;
                arr[i].northing /= smPts;
                arr[i].heading = src[i].heading;
            }

            List<vec3> smoothed = new List<vec3>(cnt);

            //calculate new headings on smoothed line
            for (int i = 1; i < cnt - 1; i++)
            {
                arr[i].heading = Math.Atan2(arr[i + 1].easting - arr[i].easting, arr[i + 1].northing - arr[i].northing);
                if (arr[i].heading < 0) arr[i].heading += glm.twoPI;
                smoothed.Add(arr[i]);
            }
            return smoothed;
        }

        /// <summary>
        /// Even spacing along a polyline, ordered so that walking it agrees with (dirX, dirY).
        /// </summary>
        private static List<vec2> ResamplePolyline(List<vec2> src, double step, double dirX, double dirY)
        {
            List<vec2> pts = new List<vec2>();
            if (src == null || src.Count < 2) return pts;

            double along = 0;
            for (int i = 0; i < src.Count - 1; i++)
                along += (src[i + 1].easting - src[i].easting) * dirX
                       + (src[i + 1].northing - src[i].northing) * dirY;

            List<vec2> line = src;
            if (along < 0) { line = new List<vec2>(src); line.Reverse(); }

            pts.Add(line[0]);
            double carry = 0;

            for (int i = 0; i < line.Count - 1; i++)
            {
                double dx = line[i + 1].easting - line[i].easting;
                double dy = line[i + 1].northing - line[i].northing;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 0.001) continue;
                dx /= len; dy /= len;

                double at = step - carry;
                while (at <= len)
                {
                    pts.Add(new vec2(line[i].easting + dx * at, line[i].northing + dy * at));
                    at += step;
                }
                carry = len - (at - step);
            }
            return pts;
        }

        //called to initiate turn
        //NV: with the turn limit feature the line swap is DEFERRED - guidance stays on
        //the ORIGINAL row line until the vehicle has actually turned off the row
        //(heading delta > 15 deg); only then the new line becomes active
        private bool turnLineSwapPending = false;

        public void YouTurnTrigger()
        {
            //trigger pulled
            isYouTurnTriggered = true;
            lastEndAtPathEnd = false;
            ResetSteerLimiter();

            if (!isGoingStraightThrough)
            {
                // Save state so we can restore if user cancels mid-turn
                savedCurvePathsAway = mf.curve.howManyPathsAway;
                savedABLinePathsAway = mf.ABLine.howManyPathsAway;
                savedCurveHeadingSameWay = mf.curve.isHeadingSameWay;
                savedABLineHeadingSameWay = mf.ABLine.isHeadingSameWay;
                savedIsTurnLeft = isTurnLeft;
                savedRowSkipsWidth = rowSkipsWidth;
                savedTurnSkips = turnSkips;
                savedPreviousBigSkip = previousBigSkip;

                if (mf.tnl.IsFeatureOn) turnLineSwapPending = true;
                else ApplyTriggerLineSwap();
            }
        }

        private void ApplyTriggerLineSwap()
        {
            mf.curve.howManyPathsAway += (isTurnLeft ^ mf.curve.isHeadingSameWay) ? rowSkipsWidth : -rowSkipsWidth;
            mf.curve.isHeadingSameWay = !mf.curve.isHeadingSameWay;

            mf.ABLine.howManyPathsAway += (isTurnLeft ^ mf.ABLine.isHeadingSameWay) ? rowSkipsWidth : -rowSkipsWidth;
            mf.ABLine.isHeadingSameWay = !mf.ABLine.isHeadingSameWay;

            if (skipMode == SkipMode.Alternative && rowSkipsWidth2 > 1)
            {
                if (--turnSkips == 0)
                {
                    isTurnLeft = !isTurnLeft;
                    turnSkips = rowSkipsWidth2 * 2 - 1;
                }
                else if (previousBigSkip = !previousBigSkip)
                    rowSkipsWidth = rowSkipsWidth2 - 1;
                else
                    rowSkipsWidth = rowSkipsWidth2;
            }
            else isTurnLeft = !isTurnLeft;
        }

        // Restores path state to before the trigger when user cancels a turn in progress
        public void RestorePreTriggerState()
        {
            if (!isYouTurnTriggered || isGoingStraightThrough) return;

            mf.curve.howManyPathsAway = savedCurvePathsAway;
            mf.curve.isHeadingSameWay = savedCurveHeadingSameWay;
            mf.ABLine.howManyPathsAway = savedABLinePathsAway;
            mf.ABLine.isHeadingSameWay = savedABLineHeadingSameWay;
            isTurnLeft = savedIsTurnLeft;
            rowSkipsWidth = savedRowSkipsWidth;
            turnSkips = savedTurnSkips;
            previousBigSkip = savedPreviousBigSkip;
        }

        //Normal copmpletion of youturn
        //F50 orchard: a turn built toward a pass on ANOTHER track - the maneuver uses
        //this lateral distance instead of rowSkips*width, and guidance switches to
        //the target track the moment the turn completes
        private double crossTurnOffset;
        private CTrk crossSwitchTrack;

        public void CompleteYouTurn()
        {
            //safety: a completed turn must always end up on the new line
            if (turnLineSwapPending) { turnLineSwapPending = false; ApplyTriggerLineSwap(); }
            if (isYouTurnTriggered && mf.tnl.IsFeatureOn && !isLineApproach && mf.sounds.isTurnSoundOn)
                mf.sounds.sndTurnEnd.Play();
            isYouTurnTriggered = false;

            //orchard: land on the next pass's track
            if (crossSwitchTrack != null)
            {
                for (int i = 0; i < mf.trk.gArr.Count; i++)
                {
                    if (mf.trk.gArr[i] != crossSwitchTrack) continue;
                    mf.trk.idx = i;
                    mf.ABLine.isABValid = false;
                    mf.curve.isCurveValid = false;
                    break;
                }
                crossSwitchTrack = null;
                crossTurnOffset = 0;
            }

            //REQ 2026-08-15-7: an approach turns the vehicle by most of a right angle while
            //the pass is pinned (REQ-6), so isHeadingSameWay still holds the direction from
            //BEFORE the maneuver. Handing guidance back with that stale direction made the
            //builder look for the turn line the way we CAME from - it found it a metre or two
            //away and fired a U-turn on the spot (field 2026-08-15 21:04: "Rigid turn built:
            //start 6,6 m ahead ... eff line 1 at 1,7 m"). The line is invalidated so both the
            //direction and the pass are re-derived from where the vehicle actually is.
            bool wasApproach = isLineApproach;

            ResetCreatedYouTurn();

            if (wasApproach)
            {
                //the DIRECTION is re-derived at once; the PASS stays held until the plan moves
                //on from it (driven to 50 % or skipped) - at speed the vehicle is still swinging
                //in when the path ends, and the nearest pass is then the one next to it
                approachHoldPass = true;
                heldEntry = null;
                mf.ABLine.isABValid = false;
                mf.curve.isCurveValid = false;
                Log.EventWriter("LineApproach: done, direction re-derived, pass held until settled");
            }

            mf.sounds.isBoundAlarming = false;
        }

        public void Set_Alternate_skips()
        {
            rowSkipsWidth2 = rowSkipsWidth;
            turnSkips = rowSkipsWidth2 * 2 - 1;
            previousBigSkip = false;
        }

        //something went seriously wrong so reset everything
        public void ResetYouTurn()
        {
            //fix you turn
            isYouTurnTriggered = false;
            mf.makeUTurnCounter = 0;
            ytList?.Clear();
            crossSwitchTrack = null;
            crossTurnOffset = 0;
            ResetCreatedYouTurn();
            mf.sounds.isBoundAlarming = false;
            isTurnCreationTooClose = false;
            isTurnCreationNotCrossingError = false;
            mf.p_239.pgn[mf.p_239.uturn] = 0;
        }

        /// <summary>
        /// REQ 2026-12-03-1: the guidance pass changed (driven onto the next one by hand, the pick ahead moved on). A turn
        /// drawn but not started belongs to the pass it was drawn from - drop it, the next fix draws it from the new pass.
        /// A started turn and the line approach own the pass (it is pinned then) and are left alone.
        /// </summary>
        public void OnPassChanged(int from, int to)
        {
            if (!mf.tnl.IsFeatureOn || isYouTurnTriggered || youTurnPhase == 0) return;
            ResetCreatedYouTurn();
            Log.EventWriter("Turn: pass " + from + " -> " + to + " before the turn started - turn drawn again from the new pass");
        }

        public void ResetCreatedYouTurn()
        {
            youTurnPhase = 0;
            ytList?.Clear();
            mf.makeUTurnCounter = 0;
            mf.p_239.pgn[mf.p_239.uturn] = 0;
            isOutSameCurve = false;
            isGoingStraightThrough = false;
            maxProgressIndexReached = 0;
            afterStopStopped = false;
            turnOvershot = false;
            turnArmed = false;
            //drop any half-seen reverse so the next turn cannot be armed by a stale edge
            reverseHeld = false;
            reverseRawSince = DateTime.MaxValue;
            kPart2List?.Clear();
            kTurnStage = 0;
            kRevReached = false;
            kRevUx = 0; kRevUy = 0;
            kDriverPaused = false;
            kFwdHeldDist = 0;
            kRevExtraDist = 0;
            ytRedIndex = -1;
            ytTailStart = -1;
            part2RedIndex = -1;
            turnLineSwapPending = false;
            isLineApproach = false;
            approachReverse = false;
        }

        #region line approach (REQ 2026-08-15-7)

        // The way back onto a pass is always the same simple shape: a straight run ALONG
        // the effective turn line, then ONE entry arc of the U entry radius into the row.
        // No free Dubins and no half turns - the straight is made long enough to reach back
        // past the vehicle, so wherever it stands the follower pulls it onto the parallel
        // first and the row is entered exactly the way a normal turn enters it.
        // Phase A only: if the arc does not fit, or the entry lies behind the vehicle,
        // nothing is built (the reverse case is phase B).
        public bool isLineApproach;

        // asked for (autosteer engaged) but not built yet: retargeting the pass needs one
        // fix to pass before the line's own reference point is on the NEW pass
        private bool approachPending;

        // the built approach is the phase B shape: straight only, waiting for room
        private bool approachReverse;

        // the pass stays held after the approach until the PLAN moves on from it
        private bool approachHoldPass;
        private CPlanEntry heldEntry;

        // the straight part reaches this far back from the entry, or past the vehicle,
        // whichever is longer. Past the arc the path stops AT the row (field 2026-08-15:
        // "nakon radijusa mora zavrsiti") - only a stub is kept so the follower has a
        // segment to hand guidance over on.
        private const double approachParallelLen = 20.0, approachRunIn = 3.0;
        /// <summary>index in the last built approach path where its run-in on the row begins</summary>
        private int approachTailIdx = -1;

        // a row crossing further ahead than this is the FAR headland, not our entry -
        // there the driver leads himself back onto the line (field 2026-08-15)
        private const double approachEntryMax = 30.0;

        // the band around the turn line is the same one the turn-area gate uses - one number,
        // one idea: this is where turning happens (field 2026-08-16)
        private const double approachZoneBand = CTurnLimitLines.turnBandWidth;

        // outside this band the "approach" would be a turn (or a nudge), not an entry
        private const double approachTurnMax = 2.09, approachTurnMin = 0.087;

        // how far along the row the field is probed when checking the plan's direction,
        // and the step of that probe
        private const double roomProbe = 60.0, roomProbeStep = 5.0;

        /// <summary>
        /// Room along the row from (e, n) in direction head that stays inside the fence, capped
        /// at roomProbe. 0 = the very first step is already outside.
        /// </summary>
        private double RoomAlongRow(double e, double n, double head)
        {
            if (mf.bnd.bndList.Count == 0) return roomProbe;   //no boundary drawn: nothing to judge

            double sx = Math.Sin(head), sy = Math.Cos(head);
            double room = 0;
            for (double d = roomProbeStep; d <= roomProbe; d += roomProbeStep)
            {
                if (!mf.bnd.IsPointInsideFenceArea(new vec2(e + sx * d, n + sy * d))) break;
                room = d;
            }
            return room;
        }

        /// <summary>
        /// Unit direction of the effective turn line at (near) the crossing point.
        /// </summary>
        private static bool TryTurnLineDir(List<vec2> eff, vec2 at, out double tx, out double ty)
        {
            tx = ty = 0;
            double best = -1;
            for (int i = 0; i < eff.Count - 1; i++)
            {
                double dx = eff[i + 1].easting - eff[i].easting;
                double dy = eff[i + 1].northing - eff[i].northing;
                double len2 = dx * dx + dy * dy;
                if (len2 < 0.0001) continue;

                double u = ((at.easting - eff[i].easting) * dx + (at.northing - eff[i].northing) * dy) / len2;
                if (u < 0) u = 0; else if (u > 1) u = 1;

                double ex = eff[i].easting + u * dx - at.easting;
                double ey = eff[i].northing + u * dy - at.northing;
                double dist = ex * ex + ey * ey;

                if (best < 0 || dist < best)
                {
                    best = dist;
                    double len = Math.Sqrt(len2);
                    tx = dx / len; ty = dy / len;
                }
            }
            return best >= 0;
        }

        /// <summary>
        /// Does the path END somewhere the maneuver is allowed? Only the part from fromIndex on
        /// is judged - the straight and the arc live in the headland, which on some fields lies
        /// OUTSIDE the fence entirely. Allowed = inside the fence, OR within the band around the
        /// turn line: field 2026-08-16, a perfectly good entry was thrown away because the row
        /// end itself sits outside the boundary on this field. The turn line is the authority on
        /// where turning happens, so the band around it is the yardstick.
        /// </summary>
        private bool PathEndsInsideField(List<vec3> path, int fromIndex)
        {
            if (mf.bnd.bndList.Count == 0) return true;   //no boundary drawn: nothing to judge

            for (int i = Math.Max(0, fromIndex); i < path.Count; i++)
            {
                if (mf.bnd.IsPointInsideFenceArea(path[i])) continue;

                double toLine = mf.tnl.DistanceToEffectiveLines(path[i].easting, path[i].northing);
                if (toLine >= 0 && toLine <= approachZoneBand) continue;

                return false;
            }
            return true;
        }

        /// <summary>
        /// Build the way back onto the ACTIVE pass: parallel along the turn line + entry arc.
        /// Called when autosteer is engaged with the vehicle off the pass.
        /// </summary>
        // REQ 2026-08-15-8: what the approach WOULD be if autosteer were engaged now. Display
        // only - built by the pure geometry, never by the real builder, so looking at the
        // screen can never change what happens when the driver actually engages.
        public List<vec3> previewList = new List<vec3>();
        private double previewLastSecond;
        private string previewLastWhy;

        /// <summary>
        /// Once a second while autosteer is OFF, work out the approach that engaging it would
        /// build. Nothing to show = empty list = nothing on screen (the driver asked for it
        /// that way); the reason goes to the log, and only when it CHANGES - a per-second
        /// line would bury the log, and the distances in it move with every fix.
        /// </summary>
        public void UpdateApproachPreview()
        {
            //REQ 2026-12-02-2: also without a plan (the pass is then rule A's, the direction from the field)
            if (!mf.tnl.IsFeatureOn || !isYouTurnBtnOn || mf.isBtnAutoSteerOn || isYouTurnTriggered)
            {
                previewList.Clear();
                previewLastWhy = null;
                return;
            }

            if (mf.secondsSinceStart - previewLastSecond < 1.0) return;
            previewLastSecond = mf.secondsSinceStart;

            bool ok = TryBuildApproachPath(out List<vec3> path, out string why);
            previewList = ok ? path : new List<vec3>();

            //compare without the numbers, so "only 3,4 m off the pass" and "only 3,6 m off
            //the pass" count as the same thing to say
            string key = WithoutNumbers(why);
            if (key != previewLastWhy)
            {
                previewLastWhy = key;
                Log.EventWriter("LineApproach preview: " + why);
            }
        }

        private static string WithoutNumbers(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            var sb = new System.Text.StringBuilder(s.Length);
            foreach (char c in s) if (!char.IsDigit(c)) sb.Append(c);
            return sb.ToString();
        }

        /// <summary>
        /// The preview, drawn the way the pending K part is drawn: grey, sparse, thin - never
        /// mistakable for a maneuver that is actually armed.
        /// </summary>
        public void DrawApproachPreview()
        {
            if (previewList.Count < 3) return;

            //bigger than the real path's dots: only every third point is drawn, so they need
            //the size to read as a line at all (field 2026-08-15)
            GL.PointSize(mf.ABLine.lineWidth + 3);
            GL.Color3(0.75f, 0.75f, 0.75f);
            GL.Begin(PrimitiveType.Points);
            for (int i = 0; i < previewList.Count; i += 3)
                GL.Vertex3(previewList[i].easting, previewList[i].northing, 0);
            GL.End();
        }

        /// <summary>
        /// Autosteer was engaged: ask for the way back onto the pass. The build itself waits
        /// for the next fix, so the guidance line's own reference point is current.
        /// </summary>
        public void RequestLineApproach()
        {
            approachPending = true;
        }

        /// <summary>
        /// Per fix: build the requested approach as soon as it can be built.
        /// </summary>
        public void UpdateLineApproach()
        {
            //PHASE B -> A: while the driver backs along the straight, ask every fix whether the
            //entry radius fits yet. The moment it does, the tail of the path becomes the arc -
            //the straight underneath him does not move, so the follower keeps its reference and
            //the maneuver simply carries on forward.
            if (isLineApproach && approachReverse && isYouTurnTriggered)
            {
                //while backing up there is nothing to convert to - the driver is making room,
                //not entering the row (his words, 2026-08-16). The check runs when he goes
                //forward again.
                if (mf.isReverse) return;

                if (TryBuildApproachPath(out List<vec3> full, out string fwhy, out bool stillReverse)
                    && !stillReverse)
                {
                    ytList = full;
                    approachReverse = false;
                    maxProgressIndexReached = 0;
                    ytRedIndex = -1;
                    FillTurnCurvature();
                    ytTailStart = approachTailIdx;
                    Log.EventWriter("LineApproach: room for the entry radius - " + fwhy);
                }
                return;
            }

            if (!approachPending) return;
            if (isYouTurnTriggered || !isYouTurnBtnOn || !mf.tnl.IsFeatureOn)
            {
                approachPending = false;
                return;
            }
            BuildLineApproach();
        }

        public void BuildLineApproach()
        {
            approachPending = false;
            if (!mf.tnl.IsFeatureOn || !isYouTurnBtnOn || isYouTurnTriggered) return;
            if (mf.trk.idx < 0 || mf.trk.idx >= mf.trk.gArr.Count) return;

            //REQ 2026-12-03-1: engaging autosteer no longer moves the line to the plan's pass (was the retarget of
            //field 2026-08-15) - the line stays the one the vehicle is on; with autosteer off the plan already leads
            //the line to its pass (CABLine / CABCurve), and the plan picks the next turn's target as always.

            if (!TryBuildApproachPath(out List<vec3> path, out string why, out bool reverseOnly))
            {
                Log.EventWriter("LineApproach: " + why + ", no maneuver");
                return;
            }

            ResetCreatedYouTurn();
            ytList = path;
            isGoingStraightThrough = true;   //target = the pass we are already on: no line swap
            isLineApproach = true;
            approachReverse = reverseOnly;
            //driven forward it gets the turn steering and hands over at the end of its run-in
            if (!reverseOnly) { FillTurnCurvature(); ytTailStart = approachTailIdx; }
            activeTurnStyle = 0;
            youTurnPhase = 10;

            Log.EventWriter("LineApproach: " + why);
            lastOvershootAsked = apLastAsked;
            lastOvershootApplied = apLastAsked + apLastExtra;
            lastTrailExtra = apLastExtra;
            lastTurnKind = 'A';

            //the driver just asked for it by engaging autosteer - no trigger window to wait for
            YouTurnTrigger();
        }

        /// <summary>
        /// The approach geometry, with NO side effects - the caller decides what to do with
        /// the result, and gets a plain-language reason when there is nothing to build. This
        /// is what lets the preview ask the same question once a second without changing
        /// anything (REQ 2026-08-15-8).
        /// </summary>
        private bool approachFlipLogged, approachFieldFlipLogged;

        public bool TryBuildApproachPath(out List<vec3> path, out string why)
        {
            return TryBuildApproachPath(out path, out why, out _);
        }

        /// <summary>
        /// Same, plus whether what came back is the PHASE B shape: just the straight along the
        /// turn line, with no entry arc - the driver backs along it until there is room.
        /// </summary>
        public bool TryBuildApproachPath(out List<vec3> path, out string why, out bool isReverseOnly)
        {
            path = null;
            why = null;
            isReverseOnly = false;

            if (mf.trk.idx < 0 || mf.trk.idx >= mf.trk.gArr.Count)
            {
                why = "no guidance line";
                return false;
            }

            //WHICH WAY the pass is driven comes from the plan. Never from the vehicle
            //heading: the approach is built exactly when the vehicle sits square to the row,
            //where a 90 deg test flips on a couple of degrees of yaw and the target jumps
            //180 deg - that is how an earlier version aimed out of the field (f05tl-14).
            CPlanEntry entry = mf.plan.IsRuntimeOn ? mf.plan.CurrentEntry() : null;
            bool noPlan = NoPlanAutoTurn;     // REQ 2026-12-02-2: without a plan the field gives the direction
            if (entry == null && !noPlan)
            {
                why = "no plan pass to lead back to";
                return false;
            }

            double rE, rN, lineHead;
            if (mf.trk.gArr[mf.trk.idx].mode == TrackMode.AB)
            {
                rE = mf.ABLine.rEastAB; rN = mf.ABLine.rNorthAB;
                lineHead = mf.ABLine.abHeading;
            }
            else
            {
                rE = mf.curve.rEastCu; rN = mf.curve.rNorthCu;
                lineHead = mf.curve.manualUturnHeading;
            }

            if (entry != null && !entry.isSameWay) lineHead += Math.PI;
            if (lineHead >= glm.twoPI) lineHead -= glm.twoPI;
            else if (lineHead < 0) lineHead += glm.twoPI;

            //REQ 2026-12-02-2: no plan - into the row the way the field lies (more room along the row)
            if (entry == null)
            {
                double roomA = RoomAlongRow(rE, rN, lineHead), roomB = RoomAlongRow(rE, rN, lineHead + Math.PI);
                if (roomB > roomA)
                {
                    lineHead += Math.PI;
                    if (lineHead >= glm.twoPI) lineHead -= glm.twoPI;
                }
            }

            //The plan's direction is an ASSUMPTION: isSameWay alternates by pass order, which
            //holds while the field is worked serpentine from the start. Open a field and resume
            //on pass 2 or 3, or from the other end, and that assumption can be the wrong way
            //round - the approach then leads out of the field (SIM 2026-08-16, only ever on the
            //first pass after opening; once a turn is done, plan and reality agree again).
            //So the field gets a veto, but only where it is unambiguous: if the plan's way has
            //no room inside the fence and the other way has, take the other way. Both open =
            //the plan decides, as before. The vehicle HEADING is still never asked - it flips
            //when the vehicle stands square to the row, which is exactly when this is built.
            double roomPlan = RoomAlongRow(rE, rN, lineHead);
            double roomBack = RoomAlongRow(rE, rN, lineHead + Math.PI);
            bool flipped = roomPlan < roomProbeStep && roomBack >= roomProbeStep;
            if (flipped)
            {
                lineHead += Math.PI;
                if (lineHead >= glm.twoPI) lineHead -= glm.twoPI;
                //REQ 2026-12-03-2: the preview asks every second - logged when it changes, not every time
                if (!approachFlipLogged)
                    Log.EventWriter("LineApproach: plan says the pass runs the other way, but there is "
                        + roomBack.ToString("N0") + " m of field that way and none the plan's way"
                        + " - approach flipped");
            }
            approachFlipLogged = flipped;

            vec3 piv = mf.pivotAxlePos;
            double rowX = Math.Sin(lineHead), rowY = Math.Cos(lineHead);
            double y0 = Math.Abs((piv.easting - rE) * rowY - (piv.northing - rN) * rowX);
            double alpha = AngleDiff(mf.fixHeading, lineHead);

            //REQ 2026-12-03-1 (owner 03.12.): ONE rule with the line pick - on the line (half a width + 0,5 m, along the
            //row within 45 deg) there is nothing to lead back to, autosteer carries on along it; off it (back from
            //refilling, across the headland) the approach along the turn line (was: on the pass and under 20 deg, then
            //only across the rows - a driver steering by hand got the cross line, one coming back from afar got none)
            if (IsOnLine(y0, alpha))
            {
                why = "on the line (" + ((int)Math.Abs(glm.toDegrees(alpha))) + " deg, " + y0.ToString("N1")
                    + " m off) - carries on along it";
                return false;
            }

            //where the row crosses the effective turn line - THAT is the entry point.
            //Field 2026-08-15 (log 20:51): probing only ALONG the drive direction found the
            //crossing 172 m away - the OPPOSITE headland. Standing at a headland about to
            //drive into the field, the crossing we want lies behind that projection, so both
            //directions are probed and the one nearer the vehicle wins.
            //Only DRAWN turn lines count: since the turn line is built with zero inset the
            //boundary ring lies ON the fence, and a parallel taken from it would run the
            //wheels along the boundary.
            vec2 rowRef = new vec2(rE, rN);
            double backHead = lineHead + Math.PI;
            if (backHead >= glm.twoPI) backHead -= glm.twoPI;

            List<vec2> effAhead = mf.tnl.GetEffPolylineByRay(rowRef, lineHead, out int liAhead, out double dAhead);
            List<vec2> effBack = mf.tnl.GetEffPolylineByRay(rowRef, backHead, out int liBack, out double dBack);

            List<vec2> eff; double entryAt; int effLine;
            if (effAhead != null && dAhead >= 0 && (effBack == null || dBack < 0 || dAhead <= dBack))
            { eff = effAhead; entryAt = dAhead; effLine = liAhead; }
            else if (effBack != null && dBack >= 0)
            { eff = effBack; entryAt = -dBack; effLine = liBack; }
            else { eff = null; entryAt = -1; effLine = -1; }

            if (eff == null || Math.Abs(entryAt) > approachEntryMax)
            {
                why = "no turn line within " + approachEntryMax.ToString("N0") + " m along the pass"
                    + (eff != null ? " (nearest " + Math.Abs(entryAt).ToString("N0") + " m)" : "");
                return false;
            }

            vec2 cross = new vec2(rE + rowX * entryAt, rN + rowY * entryAt);

            //REQ 2026-12-04-1 (owner 03.12.): the entry ALWAYS turns into the field - the row is entered on the field
            //side of the turn line it crosses. The plan's way and the fence check above are a first guess only: a vehicle
            //a little past the cross line (in the headland, or outside the fence) got the plan's way there, and the
            //entry radius led out of the field. y0, alpha and the crossing do not depend on which way the row runs.
            bool fieldFlip = !mf.tnl.IsFieldSide(effLine, cross.easting + rowX * 2.0, cross.northing + rowY * 2.0);
            if (fieldFlip)
            {
                lineHead += Math.PI;
                if (lineHead >= glm.twoPI) lineHead -= glm.twoPI;
                rowX = -rowX; rowY = -rowY;
                if (!approachFieldFlipLogged)
                    Log.EventWriter("LineApproach: entry turned toward the field (it led to the fence side of turn line "
                        + effLine + ")");
            }
            approachFieldFlipLogged = fieldFlip;

            if (!TryTurnLineDir(eff, cross, out double tx, out double ty))
            {
                why = "turn line has no usable segment";
                return false;
            }

            //the parallel is driven TOWARD the entry point
            if (tx * (cross.easting - piv.easting) + ty * (cross.northing - piv.northing) < 0)
            { tx = -tx; ty = -ty; }

            double parHead = Math.Atan2(tx, ty);
            if (parHead < 0) parHead += glm.twoPI;

            //the fillet that joins the parallel to the row: tangent points sit
            //d = R * tan(delta/2) either side of the crossing (delta = the turn itself,
            //so a row square to the headland gives the familiar d = R)
            double delta = AngleDiff(lineHead, parHead);
            double absDelta = Math.Abs(delta);
            if (absDelta > approachTurnMax || absDelta < approachTurnMin)
            {
                why = "row meets the turn line at " + ((int)glm.toDegrees(absDelta)) + " deg";
                return false;
            }

            //REQ 2026-11-16-1: the entry onto the row is the same kind of turn as the U's - with
            //curvature transitions the steering can follow - so its tangent points sit further from
            //the corner than R * tan(delta / 2) of a plain arc. A turn that is symmetric about its
            //bisector ends at (T sin delta, T + T cos delta), which gives T from where it ends.
            //REQ 2026-12-02-3: worked out in ApproachGeometry, which the pass pick without a plan asks too
            ApGeo ag = ApproachGeometry(delta);
            double R = ag.R, apSigma = ag.Sigma, d = ag.D, apOff = ag.Asked + ag.Extra, dStart = ag.DStart, need = ag.Need;
            apLastAsked = ag.Asked; apLastExtra = ag.Extra;

            vec2 tanPar = new vec2(cross.easting - tx * dStart, cross.northing - ty * dStart);
            vec2 tanRow = new vec2(cross.easting + rowX * d, cross.northing + rowY * d);

            double alongToEntry = (tanPar.easting - piv.easting) * tx + (tanPar.northing - piv.northing) * ty;

            //PHASE B (REQ 2026-08-15-7): too close to the row for the arc to fit, the entry is
            //already behind us, or the vehicle FACES THE WRONG WAY. Then the maneuver is JUST
            //the straight along the turn line: the driver backs along it (guided - the follower
            //reads the path backwards when reversing) until there is room, and the moment there
            //is, the tail becomes the entry arc. Only these two shapes exist, by the driver's
            //own decision.
            //The heading test earns its place from the field (2026-08-15): standing with the
            //target line BEHIND the vehicle, both position tests passed, so the arc was built -
            //and reaching it meant turning almost 180 deg, which the follower drove as a half
            //circle. Hysteresis, because the shape of the path must not flip back and forth
            //while the driver manoeuvres around the threshold: enter B past 90 deg, leave it
            //only under 70.
            double headErr = Math.Abs(AngleDiff(mf.fixHeading, parHead));
            bool facingWrongWay = approachReverse ? headErr > 1.22 : headErr > glm.PIBy2;

            isReverseOnly = y0 < need || alongToEntry < 0 || facingWrongWay;
            string bReason = y0 < need
                ? "only " + y0.ToString("N1") + " m off the pass, " + need.ToString("N1") + " m needed"
                : alongToEntry < 0
                    ? "entry " + (-alongToEntry).ToString("N1") + " m behind the vehicle"
                    : "facing " + ((int)glm.toDegrees(headErr)) + " deg off the straight";

            //the straight reaches back PAST the vehicle - that is what lets the follower pull
            //it onto the parallel from wherever it stands. It is NOT tested against the fence:
            //it runs along the turn line, through the headland, and on this field the headland
            //is regularly outside the fence (log 2026-08-15 21:03, "only 0,0 m of straight fits"
            //on one side of the field - the maneuver was never built there).
            double ps = Math.Max(0.2, R * 0.1);

            //a metre between points is plenty along the headland, and keeps the list short when
            //the turn line is a few hundred metres long
            double step = Math.Max(ps, 1.0);

            //REQ 2026-08-16-2: the way back FOLLOWS the turn line, it does not tangent it. With
            //three or more points the drawn line bends, and a straight laid along the local
            //segment walks away from it. The effective line already is the parallel we want
            //(the drawn line offset inward by the wheel margin), so the path is that polyline,
            //resampled and smoothed. It runs the whole line, extension included: field
            //2026-08-16, a 20 m straight ran out under the driver while he reversed and the
            //maneuver ended ("straight 20 m", then "done" seconds later).
            List<vec2> along = ResamplePolyline(eff, step, tx, ty);
            if (along.Count < 6)
            {
                why = "turn line too short to follow";
                return false;
            }

            //where the entry arc leaves the line
            int iTan = 0;
            double bestTan = double.MaxValue;
            for (int i = 0; i < along.Count; i++)
            {
                double ex2 = along[i].easting - tanPar.easting, ny2 = along[i].northing - tanPar.northing;
                double dd = ex2 * ex2 + ny2 * ny2;
                if (dd < bestTan) { bestTan = dd; iTan = i; }
            }

            //forward the path stops at the tangent point; backing up it runs to the far end
            int lastIdx = isReverseOnly ? along.Count - 1 : iTan;
            if (lastIdx < 5)
            {
                why = "no room on the turn line before the entry";
                return false;
            }

            List<vec2> run = along.GetRange(0, lastIdx + 1);

            //The follower's convention is that a path's points carry the NOSE heading, and
            //reverse travel walks them backwards (that is how the K turn's reverse leg is
            //ordered). Phase B fires exactly when the vehicle faces the other way, so laying the
            //path toward the entry put it 180 deg against the nose: driving forward threw the
            //lookahead point BEHIND the vehicle (field 2026-08-16). Same curve, laid the way the
            //vehicle looks.
            bool alongNose = isReverseOnly && facingWrongWay;
            if (alongNose) run.Reverse();

            path = new List<vec3>();
            for (int i = 0; i < run.Count; i++)
            {
                double h;
                if (i < run.Count - 1)
                {
                    h = Math.Atan2(run[i + 1].easting - run[i].easting,
                                   run[i + 1].northing - run[i].northing);
                    if (h < 0) h += glm.twoPI;
                }
                else h = path[path.Count - 1].heading;

                path.Add(new vec3(run[i].easting, run[i].northing, h));
            }

            if (isReverseOnly)
            {
                why = "reverse leg only (" + bReason + "), curve "
                    + (run.Count * step).ToString("N0") + " m";
                path = SmoothPathPoints(path, 6);
                return true;
            }

            //the entry onto the row - the same part every row entry uses (REQ 2026-11-16-1): the
            //turn onto the row with the side offset, the counter-turn back, then the straight on it;
            //the row takes over at its end. Applied only - nothing is learned from an approach.
            double turnSign = delta > 0 ? 1.0 : -1.0;
            double fwdE = Math.Sin(parHead), fwdN = Math.Cos(parHead);     // along the parallel
            List<CurvSeg> apSegs = EntryOntoRow(SegTurn(absDelta, 1, 1.0 / R), apOff, apSigma, turnPlanSpeed / 3.6, out _, out int apTail);
            var apMarks = new List<int>();
            List<vec2> entryAll = BuildCurvPath(apSegs, apSigma, 0.2, apMarks);
            int rowFrom = path.Count + apMarks[apTail] - 1;
            for (int i = 1; i < entryAll.Count; i++)
            {
                double lx = entryAll[i].easting * turnSign, ly = entryAll[i].northing;
                path.Add(new vec3(tanPar.easting + (fwdN * lx) + (fwdE * ly),
                                  tanPar.northing - (fwdE * lx) + (fwdN * ly), lineHead));
            }
            approachTailIdx = rowFrom - 1;      // the smoothing below drops the first point

            if (path.Count < 6)
            {
                path = null;
                why = "path too short to follow";
                return false;
            }

            if (!PathEndsInsideField(path, rowFrom))
            {
                path = null;
                why = "the entry into the row lies outside the field";
                return false;
            }

            //the same filter the turn paths get: no abrupt steps where the line bends, or
            //where the curve meets the entry arc
            path = SmoothPathPoints(path, 6);

            why = "built, " + y0.ToString("N1") + " m off the pass, entry "
                + entryAt.ToString("N1") + " m along it, turn " + ((int)glm.toDegrees(absDelta))
                + " deg, R " + R.ToString("N1") + " m, curve " + (run.Count * step).ToString("N0") + " m";
            return true;
        }

        #endregion

        public void FailCreate()
        {
            //fail
            isOutOfBounds = true;
            isTurnCreationTooClose = true;
            mf.mc.isOutOfBounds = true;
            youTurnPhase = 11;
        }

        public void BuildManualYouLateral(bool isTurnLeft)
        {
            //point on AB line closest to pivot axle point from ABLine PurePursuit
            if (mf.trk.idx > -1 && mf.trk.gArr.Count > 0)
            {
                if (mf.trk.gArr[mf.trk.idx].mode == TrackMode.AB)
                {
                    isHeadingSameWay = mf.ABLine.isHeadingSameWay;
                }
                else
                {
                    isHeadingSameWay = mf.curve.isHeadingSameWay;
                }
                if (isHeadingSameWay == isTurnLeft)
                {
                    mf.curve.howManyPathsAway += 1;
                    mf.ABLine.howManyPathsAway += 1;
                }
                else
                {
                    mf.curve.howManyPathsAway -= 1;
                    mf.ABLine.howManyPathsAway -= 1;
                }
                return;
            }
            else return;
        }

        //build the points and path of youturn to be scaled and transformed
        public void BuildManualYouTurn(bool isTurnRight, bool isTurnButtonTriggered)
        {
            double head;
            //point on AB line closest to pivot axle point from ABLine PurePursuit
            if (mf.trk.idx > -1 && mf.trk.gArr.Count > 0)
            {
                if (mf.trk.gArr[mf.trk.idx].mode == TrackMode.AB)
                {
                    rEastYT = mf.ABLine.rEastAB;
                    rNorthYT = mf.ABLine.rNorthAB;
                    isHeadingSameWay = mf.ABLine.isHeadingSameWay;
                    head = mf.ABLine.abHeading;
                }

                else
                {
                    rEastYT = mf.curve.rEastCu;
                    rNorthYT = mf.curve.rNorthCu;
                    isHeadingSameWay = mf.curve.isHeadingSameWay;
                    head = mf.curve.manualUturnHeading;
                }
            }
            else return;

            //grab the vehicle widths and offsets
            double turnOffset = (mf.tool.width - mf.tool.overlap) * rowSkipsWidth + (isTurnRight ? mf.tool.offset * 2.0 : -mf.tool.offset * 2.0);

            CDubins dubYouTurnPath = new CDubins();
            CDubins.turningRadius = youTurnRadius;

            //if its straight across it makes 2 loops instead so goal is a little lower then start
            if (!isHeadingSameWay) head += 3.14;
            else head -= 0.01;

            //move the start forward 2 meters, this point is critical to formation of uturn
            rEastYT += (Math.Sin(head) * 4);
            rNorthYT += (Math.Cos(head) * 4);

            //now we have our start point
            vec3 start = new vec3(rEastYT, rNorthYT, head);
            vec3 goal = new vec3();

            //now we go the other way to turn round
            head -= Math.PI;
            if (head < 0) head += glm.twoPI;

            //set up the goal point for Dubins
            goal.heading = head;
            if (isTurnButtonTriggered)
            {
                if (isTurnRight)
                {
                    goal.easting = rEastYT - (Math.Cos(-head) * turnOffset);
                    goal.northing = rNorthYT - (Math.Sin(-head) * turnOffset);
                }
                else
                {
                    goal.easting = rEastYT + (Math.Cos(-head) * turnOffset);
                    goal.northing = rNorthYT + (Math.Sin(-head) * turnOffset);
                }
            }

            //generate the turn points
            ytList = dubYouTurnPath.GenerateDubins(start, goal);

            isTurnLeft = !isTurnRight;
            YouTurnTrigger();
        }

        public int onA;
        private int maxProgressIndexReached = 0;

        /// <summary>
        /// Meters left along the turn path from the point the vehicle is at - shown
        /// on the HUD during the maneuver instead of the raw path-point index (onA)
        /// the stock display leaked (HUD cleanup 2026-07-11).
        /// </summary>
        public double RemainingTurnDistance()
        {
            double d = 0;
            for (int i = Math.Max(0, onA); i < ytList.Count - 1; i++)
                d += glm.Distance(ytList[i], ytList[i + 1]);
            return d;
        }

        /// <summary>
        /// Field fix 2c (2026-07-10): which way the driver should drive during the
        /// split K maneuver. 1 = forward, -1 = reverse, 0 = no instruction (not a
        /// running K turn). Drawn big on the HUD with a beep on every change.
        /// </summary>
        public int GuidedDriveDir()
        {
            if (!isYouTurnTriggered || !mf.tnl.IsFeatureOn || activeTurnStyle != 1) return 0;
            if (kTurnStage == 1)
            {
                //field 2026-07-16: REVERSE is allowed from the moment the pivot
                //leaves the exit radius onto the straight tangent - the vehicle
                //heading matching the tangent (path end) heading marks that spot
                //(during the lead-in and the arc the headings differ)
                if (ytList.Count > 1 && Math.Abs(AngleDiff(mf.fixHeading,
                        ytList[ytList.Count - 1].heading)) < 0.14) return -1;
                return 1;
            }
            //field 2026-07-16: FORWARD only after some reverse past the stop point - flipping right at it
            //proved too early on the field (REQ 2026-12-02-1: KRevPastStop instead of a whole wheelbase)
            if (kTurnStage == 2)
                return (kRevReached && kRevExtraDist > KRevPastStop) ? 1 : -1;
            return 1;
        }

        //determine distance from youTurn guidance line
        public bool DistanceFromYouTurnLine()
        {
            //grab a copy from main - the steer position
            double minDistA = 1000000, minDistB = 1000000;
            int ptCount = ytList.Count;

            if (ptCount > 0)
            {
                //NV: the maneuver has really begun once the vehicle has TURNED OFF the row
                //(heading delta to the row > 15 deg = into the exit radius). Before that the
                //pattern is forward-only: reversing or creeping (< 0.4 km/h) un-triggers the
                //turn (guidance returns to the ORIGINAL row line, the built turn stays armed;
                //driving forward re-triggers it). After turning off, reversing in the K stage
                //machine goes straight to the guided reverse leg instead.
                //REQ 2026-08-15-7: an approach is exempt - the driver engages autosteer while
                //standing still, so this would un-trigger it on the very next fix and nothing
                //would ever bring it back (the vehicle is far past the path start, so the
                //trigger window cannot fire again).
                bool turnedOff = Math.Abs(AngleDiff(mf.fixHeading, ytList[0].heading)) > 0.26;
                if (mf.tnl.IsFeatureOn && !isLineApproach && (kTurnStage == 0 || kTurnStage == 1) && !turnedOff
                    && (mf.isReverse || Math.Abs(mf.avgSpeed) < 0.4))
                {
                    //nothing was swapped yet if the swap is still pending - just un-trigger
                    if (!turnLineSwapPending) RestorePreTriggerState();
                    turnLineSwapPending = false;
                    isYouTurnTriggered = false;
                    maxProgressIndexReached = 0;
                    return false;
                }

                //the vehicle has turned off the row -> NOW the new line becomes active
                if (mf.tnl.IsFeatureOn && turnLineSwapPending && turnedOff)
                {
                    turnLineSwapPending = false;
                    ApplyTriggerLineSwap();
                }

                //NV rigid K split: part 1 forward -> GUIDED reverse back along the tangent
                //line -> swap to part 2 -> forward again. Autosteer stays on the whole time.
                if (mf.tnl.IsFeatureOn && kTurnStage > 0)
                {
                    vec3 kPiv = mf.isStanleyUsed ? mf.steerAxlePos : mf.pivotAxlePos;

                    if (kTurnStage == 1 && mf.isReverse)
                    {
                        kTurnStage = 2;
                        //guidance for the reverse leg = the straight tangent line from the
                        //reverse stop point (start of part 2) to the end of part 1; ordered
                        //forward so the follower's reverse walk (backward) guides correctly
                        if (kPart2List.Count > 0 && ytList.Count > 1)
                        {
                            vec3 pEnd = ytList[ytList.Count - 1];
                            vec3 rStop = kPart2List[0];
                            double dxr = pEnd.easting - rStop.easting, dyr = pEnd.northing - rStop.northing;
                            double lenR = Math.Sqrt(dxr * dxr + dyr * dyr);
                            if (lenR > 1.0)
                            {
                                //extend the leg 15 m BEHIND the reverse stop point so
                                //reversing too far never loses guidance
                                double ux = dxr / lenR, uy = dyr / lenR;
                                kRevUx = -ux; kRevUy = -uy;     // backing up = from the part 1 end towards the stop point
                                double sx = rStop.easting - ux * 15.0, sy = rStop.northing - uy * 15.0;
                                double tot = lenR + 15.0;
                                double hR = Math.Atan2(dxr, dyr);
                                if (hR < 0) hR += glm.twoPI;
                                int nR = Math.Max(2, (int)(tot / 0.5));
                                ytList.Clear();
                                for (int i2 = 0; i2 <= nR; i2++)
                                    ytList.Add(new vec3(sx + ux * tot * i2 / nR, sy + uy * tot * i2 / nR, hR));
                                ytRedIndex = -1;
                                ptCount = ytList.Count;
                            }
                        }
                    }

                    if (kTurnStage == 2)
                    {
                        //full search each frame - the closest point walks BACK down the leg
                        maxProgressIndexReached = 0;

                        //REQ 2026-11-16-1: measured ALONG the reverse leg - a reverse driven by hand (pulled
                        //implement, or the driver took the wheel) seldom passes within 2 m of the point
                        bool passedStop = kRevUx != 0 || kRevUy != 0
                            ? kPart2List.Count > 3 && ((kPiv.easting - kPart2List[0].easting) * kRevUx) + ((kPiv.northing - kPart2List[0].northing) * kRevUy) > -0.3
                            : kPart2List.Count > 3 && glm.Distance(kPiv, kPart2List[0]) < 2.0;
                        if (!kRevReached && passedStop)
                        {
                            kRevReached = true;
                            kRevExtraDist = 0;
                        }

                        //field 2026-07-16: the stop point alone proved too shallow - keep reversing
                        //KRevPastStop PAST it before part 2 (and the FORWARD cue) are allowed
                        //(REQ 2026-12-02-1: was a whole wheelbase)
                        if (kRevReached && mf.isReverse)
                            kRevExtraDist += Math.Abs(mf.distanceCurrentStepFix);
                        bool kRevFar = kRevReached && kRevExtraDist > KRevPastStop;

                        //field fix 2a (2026-07-10): a power-shuttle reverser flips
                        //reverse->forward without the speed dropping under the stop
                        //threshold - forward motion held over 0.3 m counts as the
                        //direction change too, not just a full stop
                        if (kRevFar && !mf.isReverse)
                            kFwdHeldDist += Math.Abs(mf.distanceCurrentStepFix);
                        else
                            kFwdHeldDist = 0;

                        //the reverse guide line stays active while still reversing;
                        //part 2 (new-row entry) activates on a stop OR a held
                        //direction change (reverser)
                        if (kRevFar && (Math.Abs(mf.avgSpeed) < 0.3 || kFwdHeldDist > 0.3))
                        {
                            kRevReached = false;
                            kFwdHeldDist = 0;
                            ytList.Clear();
                            ytList.AddRange(kPart2List);
                            kPart2List.Clear();
                            ytRedIndex = part2RedIndex;
                            part2RedIndex = -1;
                            ytTailStart = part2TailStart;
                            part2TailStart = -1;
                            FillTurnCurvature();
                            kTurnStage = 3;
                            //the forward entry is AOG's again: status back to 1 = the module engages (as the tablet button)
                            if (kDriverPaused || mf.tool.isToolTrailing)
                                Log.EventWriter("K turn: forward entry, autosteer takes over again");
                            kDriverPaused = false;
                            A = 0; B = 1;
                            ptCount = ytList.Count;
                        }
                    }
                }
                bool kSplitHold = mf.tnl.IsFeatureOn && (kTurnStage == 1 || kTurnStage == 2);

                //field fix 2b v2 (2026-07-15): v1 measured the front axle against the
                //heading of the path's LAST segment - that is the diagonal entry leg,
                //not the row line, so the side never flipped and the turn still ran to
                //the end of the path. The red index is where the entry leg CROSSES the
                //new row's line, so the turn now ends when the follower reaches it
                //(pure pursuit: the lookahead point, stanley: the front axle) - see
                //the checks in the two follower branches below.

                if (mf.isStanleyUsed)
                {
                    vec3 pivot = mf.steerAxlePos;

                    //find the closest 2 points to current fix
                    //Start search from max progress minus small lookback to prevent jumping back to start
                    //when start and end positions overlap
                    //REQ 2026-08-15-7: the forward-only search exists so a turn cannot snap
                    //back to its own start where start and end overlap. An approach is driven
                    //BOTH ways - reversing along the straight is the whole point of phase B -
                    //so there the index must be free to walk back. Field 2026-08-16: without
                    //this the goal point froze a few metres along and the vehicle tried to
                    //spin around to reach it.
                    int searchStartIndex = isLineApproach ? 0 : Math.Max(0, maxProgressIndexReached - 5);
                    for (int t = searchStartIndex; t < ptCount; t++)
                    {
                        double dist = ((pivot.easting - ytList[t].easting) * (pivot.easting - ytList[t].easting))
                                        + ((pivot.northing - ytList[t].northing) * (pivot.northing - ytList[t].northing));
                        if (dist < minDistA)
                        {
                            minDistB = minDistA;
                            B = A;
                            minDistA = dist;
                            A = t;
                        }
                        else if (dist < minDistB)
                        {
                            minDistB = dist;
                            B = t;
                        }
                    }

                    //REQ 2026-08-15-7: 4 m (16 = squared) says "the vehicle is not on this
                    //path any more, the turn is over" - true for a turn, which always starts
                    //ON the row. An approach is the opposite by design: the straight lies on
                    //the turn line and the vehicle is 10-30 m away, waiting to be picked up.
                    //Field 2026-08-15: this dropped the approach on the very first fix, the
                    //normal builder took over, swapped the line and drove a half circle.
                    double giveUpDist = isLineApproach ? 2500.0 : 16.0;   //50 m vs 4 m
                    if (minDistA > giveUpDist)
                    {
                        CompleteYouTurn();
                        return false;
                    }

                    //just need to make sure the points continue ascending or heading switches all over the place
                    if (A > B)
                    {
                        (B, A) = (A, B);
                    }

                    //minDistA = 100;
                    //int closestPt = 0;
                    //for (int i = 0; i < ptCount; i++)
                    //{
                    //    double distancePiv = glm.DistanceSquared(ytList[i], pivot);
                    //    if (distancePiv < minDistA)
                    //    {
                    //        minDistA = distancePiv;
                    //    }
                    //}

                    //feed backward to turn slower to keep pivot on
                    if (A < 0)
                    {
                        A = 0;
                    }
                    B = A + 1;

                    // Track maximum progress through the path
                    if (A > maxProgressIndexReached)
                        maxProgressIndexReached = A;

                    // Only complete if we've progressed through at least 50% of the path
                    // This prevents premature completion when start and end positions are the same
                    bool hasProgressedEnough = maxProgressIndexReached > (ptCount / 2);

                    //field fix 2b v2: stanley steers the FRONT axle - it crossing the
                    //new row's line (the red index) ends the K turn, the line takes over
                    if (mf.tnl.IsFeatureOn && kTurnStage == 3 && !mf.isReverse
                        && ytRedIndex > 0 && B >= ytRedIndex)
                    {
                        CompleteYouTurn();
                        return false;
                    }

                    //return and reset if too far away or end of the line
                    //(K split holds at the end of part 1 - the reverse leg follows)
                    //an approach ends at the row - but only if the driver is going FORWARD;
                    //in reverse he is still working his way back along the straight
                    if (B >= ptCount - 1 && hasProgressedEnough && !kSplitHold
                        && !(isLineApproach && mf.isReverse))
                    {
                        CompleteYouTurn();
                        return false;
                    }

                    //turn limit lines: a U-turn has no reverse phase, so backing up after the
                    //arc means the driver is on the new row - end the turn, hand back to the line.
                    //An APPROACH is exempt (REQ 2026-08-15-7): reversing is part of it, phase B is
                    //driven backwards on purpose, and ending it here made the target line jump.
                    if (mf.tnl.IsFeatureOn && !isLineApproach
                        && activeTurnStyle == 0 && mf.isReverse && hasProgressedEnough)
                    {
                        CompleteYouTurn();
                        return false;
                    }

                    if (activeTurnStyle == 1 && mf.isReverse)
                    {
                        if (!mf.tnl.IsFeatureOn)
                        {
                            CompleteYouTurn();
                            return true;
                        }
                        //rigid K: stage 1/2 reverse is GUIDED (keep steering along the path);
                        //stage 0/3 after the crossing -> hand the guided reverse to the AB line
                        if (kTurnStage != 1 && kTurnStage != 2 && hasProgressedEnough)
                        {
                            CompleteYouTurn();
                            return false;
                        }
                    }

                    //get the distance from currently active AB line, precalc the norm of line
                    double dx = ytList[B].easting - ytList[A].easting;
                    double dz = ytList[B].northing - ytList[A].northing;
                    if (Math.Abs(dx) < Double.Epsilon && Math.Abs(dz) < Double.Epsilon) return false;

                    double abHeading = ytList[A].heading;

                    //how far from current AB Line is steer point 90 degrees from steer position
                    distanceFromCurrentLine = ((dz * pivot.easting) - (dx * pivot.northing) + (ytList[B].easting
                                * ytList[A].northing) - (ytList[B].northing * ytList[A].easting))
                                    / Math.Sqrt((dz * dz) + (dx * dx));

                    //Calc point on ABLine closest to current position and 90 degrees to segment heading
                    double U = (((pivot.easting - ytList[A].easting) * dx)
                                + ((pivot.northing - ytList[A].northing) * dz))
                                / ((dx * dx) + (dz * dz));

                    //critical point used as start for the uturn path - critical
                    rEastYT = ytList[A].easting + (U * dx);
                    rNorthYT = ytList[A].northing + (U * dz);

                    //the first part of stanley is to extract heading error
                    double abFixHeadingDelta = (pivot.heading - abHeading);

                    //Fix the circular error - get it from -Pi/2 to Pi/2
                    if (abFixHeadingDelta > Math.PI) abFixHeadingDelta -= Math.PI;
                    else if (abFixHeadingDelta < Math.PI) abFixHeadingDelta += Math.PI;
                    if (abFixHeadingDelta > glm.PIBy2) abFixHeadingDelta -= Math.PI;
                    else if (abFixHeadingDelta < -glm.PIBy2) abFixHeadingDelta += Math.PI;

                    if (mf.isReverse) abFixHeadingDelta *= -1;
                    //normally set to 1, less then unity gives less heading error.
                    abFixHeadingDelta *= mf.vehicle.stanleyHeadingErrorGain;
                    if (abFixHeadingDelta > 0.74) abFixHeadingDelta = 0.74;
                    if (abFixHeadingDelta < -0.74) abFixHeadingDelta = -0.74;

                    //the non linear distance error part of stanley
                    steerAngleYT = Math.Atan((distanceFromCurrentLine * mf.vehicle.stanleyDistanceErrorGain) / ((mf.avgSpeed * 0.277777) + 1));

                    //clamp it to max 42 degrees
                    if (steerAngleYT > 0.74) steerAngleYT = 0.74;
                    if (steerAngleYT < -0.74) steerAngleYT = -0.74;

                    //add them up and clamp to max in vehicle settings
                    steerAngleYT = glm.toDegrees((steerAngleYT + abFixHeadingDelta * mf.vehicle.uturnCompensation) * -1.0);
                    if (steerAngleYT < -mf.vehicle.maxSteerAngle) steerAngleYT = -mf.vehicle.maxSteerAngle;
                    if (steerAngleYT > mf.vehicle.maxSteerAngle) steerAngleYT = mf.vehicle.maxSteerAngle;
                }
                else
                {
                    vec3 pivot = mf.pivotAxlePos;

                    //find the closest 2 points to current fix
                    //Start search from max progress minus small lookback to prevent jumping back to start
                    //when start and end positions overlap
                    //REQ 2026-08-15-7: the forward-only search exists so a turn cannot snap
                    //back to its own start where start and end overlap. An approach is driven
                    //BOTH ways - reversing along the straight is the whole point of phase B -
                    //so there the index must be free to walk back. Field 2026-08-16: without
                    //this the goal point froze a few metres along and the vehicle tried to
                    //spin around to reach it.
                    int searchStartIndex = isLineApproach ? 0 : Math.Max(0, maxProgressIndexReached - 5);
                    for (int t = searchStartIndex; t < ptCount; t++)
                    {
                        double dist = ((pivot.easting - ytList[t].easting) * (pivot.easting - ytList[t].easting))
                                        + ((pivot.northing - ytList[t].northing) * (pivot.northing - ytList[t].northing));
                        if (dist < minDistA)
                        {
                            minDistB = minDistA;
                            B = A;
                            minDistA = dist;
                            A = t;
                        }
                        else if (dist < minDistB)
                        {
                            minDistB = dist;
                            B = t;
                        }
                    }

                    //just need to make sure the points continue ascending or heading switches all over the place
                    if (A > B)
                    {
                        (B, A) = (A, B);
                    }

                    onA = A;

                    // Track maximum progress through the path
                    if (A > maxProgressIndexReached)
                        maxProgressIndexReached = A;

                    double distancePiv = glm.Distance(ytList[A], pivot);

                    // Only complete if we've progressed through at least 50% of the path
                    // This prevents premature completion when start and end positions are the same
                    bool hasProgressedEnough = maxProgressIndexReached > (ptCount / 2);

                    //(K split holds at the end of part 1 - the reverse leg follows)
                    //An approach is exempt from "2 m off the path = done": it starts with the
                    //vehicle far from the straight on purpose, and it ends at the row only when
                    //the driver is going forward (same rule as the Stanley branch).
                    bool offPathDone = A > 0 && distancePiv > 2 && !isLineApproach;
                    bool atPathEnd = B >= ptCount - 1 && !(isLineApproach && mf.isReverse);
                    if ((offPathDone || atPathEnd) && hasProgressedEnough && !kSplitHold)
                    {
                        lastEndAtPathEnd = atPathEnd;
                        CompleteYouTurn();
                        return false;
                    }

                    //turn limit lines: U-turn has no reverse phase - backing up after the arc
                    //ends the turn and hands guidance back to the AB/curve line. An APPROACH is
                    //exempt (REQ 2026-08-15-7) - reversing is part of it, phase B is driven
                    //backwards on purpose.
                    if (mf.tnl.IsFeatureOn && !isLineApproach
                        && activeTurnStyle == 0 && mf.isReverse && hasProgressedEnough)
                    {
                        CompleteYouTurn();
                        return false;
                    }

                    //rigid K: stage 1/2 reverse is GUIDED; stage 0/3 after the crossing ->
                    //hand the guided reverse to the AB line (stock case stays in the goal loop)
                    if (mf.tnl.IsFeatureOn && activeTurnStyle == 1 && mf.isReverse
                        && kTurnStage != 1 && kTurnStage != 2 && hasProgressedEnough)
                    {
                        CompleteYouTurn();
                        return false;
                    }

                    //get the distance from currently active AB line
                    double dx = ytList[B].easting - ytList[A].easting;
                    double dz = ytList[B].northing - ytList[A].northing;

                    if (Math.Abs(dx) < double.Epsilon && Math.Abs(dz) < double.Epsilon) return false;

                    //how far from current AB Line is fix
                    distanceFromCurrentLine = ((dz * pivot.easting) - (dx * pivot.northing) + (ytList[B].easting
                                * ytList[A].northing) - (ytList[B].northing * ytList[A].easting))
                                    / Math.Sqrt((dz * dz) + (dx * dx));

                    // ** Pure pursuit ** - calc point on ABLine closest to current position
                    double U = (((pivot.easting - ytList[A].easting) * dx)
                                + ((pivot.northing - ytList[A].northing) * dz))
                                / ((dx * dx) + (dz * dz));

                    rEastYT = ytList[A].easting + (U * dx);
                    rNorthYT = ytList[A].northing + (U * dz);

                    //sharp turns on you turn.
                    //update base on autosteer settings and distance from line
                    double goalPointDistance = mf.vehicle.UpdateGoalPointDistance(mf.tnl.IsFeatureOn);

                    //goalPointDistance *= mf.vehicle.uturnCompensation;

                    isHeadingSameWay = true;
                    bool ReverseHeading = !mf.isReverse;

                    int count = ReverseHeading ? 1 : -1;
                    vec3 start = new vec3(rEastYT, rNorthYT, 0);
                    double distSoFar = 0;
                    int goalIdx = ReverseHeading ? B : A;   //path index the goal point lands on

                    for (int i = ReverseHeading ? B : A; i < ptCount && i >= 0; i += count)
                    {
                        // used for calculating the length squared of next segment.
                        double tempDist = glm.Distance(start, ytList[i]);

                        //will we go too far?
                        if ((tempDist + distSoFar) > goalPointDistance)
                        {
                            double j = (goalPointDistance - distSoFar) / tempDist; // the remainder to yet travel

                            goalPointYT.easting = (((1 - j) * start.easting) + (j * ytList[i].easting));
                            goalPointYT.northing = (((1 - j) * start.northing) + (j * ytList[i].northing));
                            goalIdx = i;
                            break;
                        }
                        else distSoFar += tempDist;

                        start = ytList[i];

                        if (i == ptCount - 1)//goalPointDistance is longer than remaining u-turn
                        {
                            //REQ 2026-11-06-1: with the straight on the new row the turn does not end
                            //here - aim ahead along the row (the lookahead stays as long as it is) and let
                            //the vehicle reach the end of the straight; the check on the closest points
                            //above hands over to the line there
                            if (ytTailStart > 0 && ptCount > 2 && !(isLineApproach && approachReverse))
                            {
                                double ex = ytList[ptCount - 1].easting - ytList[ptCount - 2].easting;
                                double ey = ytList[ptCount - 1].northing - ytList[ptCount - 2].northing;
                                double el = Math.Sqrt(ex * ex + ey * ey);
                                if (el > 1e-6)
                                {
                                    double more = Math.Max(0, goalPointDistance - distSoFar);
                                    goalPointYT.easting = ytList[ptCount - 1].easting + ex / el * more;
                                    goalPointYT.northing = ytList[ptCount - 1].northing + ey / el * more;
                                    break;
                                }
                            }
                            if (kSplitHold)
                            {
                                //K split: hold at the end of part 1, aim at the last point
                                //until the driver reverses (guided) back toward part 2
                                goalPointYT.easting = ytList[ptCount - 1].easting;
                                goalPointYT.northing = ytList[ptCount - 1].northing;
                                break;
                            }
                            CompleteYouTurn();
                            return false;
                        }

                        if (!mf.tnl.IsFeatureOn && activeTurnStyle == 1 && mf.isReverse)
                        {
                            CompleteYouTurn();
                            return true;
                        }
                    }

                    //field fix 2b v2 (2026-07-15): the K turn ends the moment the
                    //LOOKAHEAD point passes the new row's line (the red index is where
                    //the entry leg crosses it) - the AB line takes over for the merge
                    if (mf.tnl.IsFeatureOn && kTurnStage == 3 && !mf.isReverse
                        && ytRedIndex > 0 && goalIdx >= ytRedIndex)
                    {
                        CompleteYouTurn();
                        return false;
                    }

                    //calc "D" the distance from pivot axle to lookahead point
                    double goalPointDistanceSquared = glm.DistanceSquared(goalPointYT.northing, goalPointYT.easting, pivot.northing, pivot.easting);

                    //calculate the the delta x in local coordinates and steering angle degrees based on wheelbase
                    double localHeading = glm.twoPI - mf.fixHeading;
                    ppRadiusYT = goalPointDistanceSquared / (2 * (((goalPointYT.easting - pivot.easting) * Math.Cos(localHeading)) + ((goalPointYT.northing - pivot.northing) * Math.Sin(localHeading))));

                    steerAngleYT = glm.toDegrees(Math.Atan(2 * (((goalPointYT.easting - pivot.easting) * Math.Cos(localHeading))
                        + ((goalPointYT.northing - pivot.northing) * Math.Sin(localHeading))) * mf.vehicle.VehicleConfig.Wheelbase / goalPointDistanceSquared));

                    steerAngleYT *= mf.vehicle.uturnCompensation;

                    //REQ 2026-11-16-1: rigid U driven forward - the wheel angle comes from the curvature
                    //of the path itself, read ahead by the lead time (the steering needs that long to
                    //get there); the offset from the path and the heading error only correct the rest.
                    //The pure pursuit above still places the goal point for the display.
                    turnCurvActive = false;
                    if (mf.tnl.IsFeatureOn && !mf.isReverse && HasTurnCurvature()
                        && !(isLineApproach && approachReverse))
                    {
                        //REQ 2026-11-16-1 (sim 16.11.): the reference is a SMOOTH point on the path - the
                        //segment through the closest point that the pivot projects onto, the position
                        //interpolated along it, the direction interpolated between the two vertex
                        //tangents. The direction of one segment (A->B) is a staircase: inside a segment
                        //the heading error grew, at the next point it dropped back - a sawtooth of 3-5
                        //deg on the wheel at every point of the bend.
                        int ci = A;
                        double bd = double.MaxValue;
                        for (int t2 = Math.Max(0, A - 3); t2 <= Math.Min(ptCount - 1, A + 3); t2++)
                        {
                            double dd = glm.DistanceSquared(pivot.northing, pivot.easting, ytList[t2].northing, ytList[t2].easting);
                            if (dd < bd) { bd = dd; ci = t2; }
                        }
                        int si = ci;
                        if (ci > 0)
                        {
                            double ax = ytList[ci].easting - ytList[ci - 1].easting, ay = ytList[ci].northing - ytList[ci - 1].northing;
                            if ((pivot.easting - ytList[ci].easting) * ax + (pivot.northing - ytList[ci].northing) * ay < 0) si = ci - 1;
                        }
                        if (si > ptCount - 2) si = ptCount - 2;
                        double sx = ytList[si + 1].easting - ytList[si].easting, sy = ytList[si + 1].northing - ytList[si].northing;
                        double sl2 = sx * sx + sy * sy, sl = Math.Sqrt(Math.Max(1e-12, sl2));
                        double ft = sl2 > 1e-12 ? ((pivot.easting - ytList[si].easting) * sx + (pivot.northing - ytList[si].northing) * sy) / sl2 : 0;
                        if (ft < 0) ft = 0; else if (ft > 1) ft = 1;
                        double h0 = VertexHeading(si), h1 = VertexHeading(si + 1);
                        double hRef = h0 + (AngleDiff(h1, h0) * ft);
                        double pE = ytList[si].easting + (sx * ft), pN = ytList[si].northing + (sy * ft);

                        double psi = AngleDiff(mf.fixHeading, hRef);
                        double eLat = ((pivot.easting - pE) * Math.Cos(hRef)) - ((pivot.northing - pN) * Math.Sin(hRef));   // + = right

                        //An approach starts with the vehicle anywhere - far from its path the pure
                        //pursuit above is the better driver (it simply aims at the path). The
                        //curvature steering takes over as the vehicle closes in: fully within
                        //0.4 m and 20 deg, not at all beyond 1 m or 40 deg.
                        double w = 1.0;
                        if (isLineApproach)
                        {
                            double wE = 1.0 - (Math.Abs(eLat) - 0.4) / 0.6, wP = 1.0 - (Math.Abs(psi) - 0.35) / 0.35;
                            w = Math.Max(0.0, Math.Min(1.0, wE)) * Math.Max(0.0, Math.Min(1.0, wP));
                        }

                        if (psi > 0.7) psi = 0.7; else if (psi < -0.7) psi = -0.7;
                        if (eLat > 1.5) eLat = 1.5; else if (eLat < -1.5) eLat = -1.5;

                        //the curvature ahead: lead time + what the command limiter will lag behind
                        GetSteerLimits(out double vMax, out double aMax);
                        double vms = Math.Max(0.3, Math.Abs(mf.avgSpeed) / 3.6);
                        double lead = Math.Max(0.0, Math.Min(1.0, Properties.VehicleSettings.Default.setTurn_leadTime))
                            + (vMax / (2.0 * aMax));
                        double fi = si + ft + (vms * lead / Math.Max(0.05, sl));
                        if (fi > ptCount - 1) fi = ptCount - 1;
                        int i0 = (int)fi, i1 = Math.Min(ptCount - 1, i0 + 1);
                        double kff = ytCurv[i0] + ((ytCurv[i1] - ytCurv[i0]) * (fi - i0));

                        //feedback; the optional filter (backup, default off) acts on it only - never on
                        //the curvature ahead, which would lose the lead
                        double fb = (turnGainOffset * eLat) + (turnGainHeading * psi);
                        double tau = Math.Max(0.0, Math.Min(0.5, Properties.VehicleSettings.Default.setTurn_fbFilter));
                        double dtF = Math.Max(0.02, Math.Min(0.5, (DateTime.UtcNow - fbFiltTime).TotalSeconds));
                        fbFiltTime = DateTime.UtcNow;
                        if (tau < 0.01 || !fbFiltOn) fbFilt = fb;
                        else fbFilt += (fb - fbFilt) * dtF / (tau + dtF);
                        fbFiltOn = true;

                        double kCmd = kff - fbFilt;
                        double curvAngle = glm.toDegrees(Math.Atan(mf.vehicle.VehicleConfig.Wheelbase * kCmd));
                        turnCurvCmd = kCmd;
                        turnCurvActive = w > 0.5;
                        steerAngleYT = (w * curvAngle) + ((1.0 - w) * steerAngleYT);
                        if (w > 0.99) ppRadiusYT = Math.Abs(kCmd) > 0.002 ? 1.0 / kCmd : 500;
                    }

                    //REQ 2026-11-16-1: the wheel angle command may change no faster than the steering
                    //can follow, and that speed may itself change no faster than the steering can
                    //accelerate - no sudden steps, no sudden reversals. Rigid turns only (feature on).
                    if (mf.tnl.IsFeatureOn) steerAngleYT = LimitSteerCommand(steerAngleYT);

                    if (steerAngleYT < -mf.vehicle.maxSteerAngle) steerAngleYT = -mf.vehicle.maxSteerAngle;
                    if (steerAngleYT > mf.vehicle.maxSteerAngle) steerAngleYT = mf.vehicle.maxSteerAngle;

                    if (ppRadiusYT < -500) ppRadiusYT = -500;
                    if (ppRadiusYT > 500) ppRadiusYT = 500;

                    radiusPointYT.easting = pivot.easting + (ppRadiusYT * Math.Cos(localHeading));
                    radiusPointYT.northing = pivot.northing + (ppRadiusYT * Math.Sin(localHeading));

                    //distance is negative if on left, positive if on right
                    if (!isHeadingSameWay)
                        distanceFromCurrentLine *= -1.0;
                }

                //used for smooth mode
                mf.vehicle.modeActualXTE = (distanceFromCurrentLine);

                //Convert to centimeters
                mf.guidanceLineDistanceOff = (short)Math.Round(distanceFromCurrentLine * 1000.0, MidpointRounding.AwayFromZero);
                mf.guidanceLineSteerAngle = (short)(steerAngleYT * 100);
                return true;
            }
            else
            {
                CompleteYouTurn();
                return false;
            }
        }

        //Duh.... What does this do....
        public void DrawYouTurn()
        {
            if (ytList.Count < 3) return;

            GL.PointSize(mf.ABLine.lineWidth + 2);

            //field feedback 2026-07-27: green is an ACTION cue, not a status. Blue while the
            //maneuver is ready but still far away, green only inside the trigger tolerance
            //(= stop now / shuttle forward now). Same scheme as the HUD text and arrow.
            //With the turn limit lines off, turnArmed is never fed - keep the stock green.
            if (isYouTurnTriggered)
                GL.Color3(0.95f, 0.5f, 0.95f);            //maneuver running
            else if (isOutOfBounds || turnOvershot)
                GL.Color3(0.9495f, 0.395f, 0.325f);      //red: overshot (reverse) or out of bounds
            else if (!mf.tnl.IsFeatureOn || turnArmed)
                GL.Color3(0.395f, 0.925f, 0.30f);        //green: inside the tolerance - act now
            else
                GL.Color3(0.35f, 0.65f, 0.95f);          //light blue: ready, still approaching

            GL.Begin(PrimitiveType.Points);
            for (int i = 0; i < ytList.Count; i++)
            {
                GL.Vertex3(ytList[i].easting, ytList[i].northing, 0);
            }
            GL.End();

            //NV rigid turns: red tail = overshoot / crossing past the new row (reverse there)
            if (ytRedIndex > 0 && ytRedIndex < ytList.Count)
            {
                GL.Color3(0.9495f, 0.395f, 0.325f);
                GL.Begin(PrimitiveType.Points);
                int redEnd = ytTailStart > ytRedIndex ? ytTailStart : ytList.Count;
                for (int i = ytRedIndex; i < redEnd; i++)
                    GL.Vertex3(ytList[i].easting, ytList[i].northing, 0);
                GL.End();
            }

            //REQ 2026-11-06-1: the straight on the new row, orange
            if (ytTailStart > 0 && ytTailStart < ytList.Count)
            {
                GL.Color3(0.95f, 0.65f, 0.15f);
                GL.Begin(PrimitiveType.Points);
                for (int i = ytTailStart; i < ytList.Count; i++)
                    GL.Vertex3(ytList[i].easting, ytList[i].northing, 0);
                GL.End();
            }

            //K split: pending part 2 drawn sparse/dim (dotted) until the reverse is driven
            if (kTurnStage > 0 && kTurnStage < 3 && kPart2List.Count > 0)
            {
                GL.PointSize(mf.ABLine.lineWidth);
                GL.Color3(0.75f, 0.75f, 0.75f);
                GL.Begin(PrimitiveType.Points);
                for (int i = 0; i < kPart2List.Count; i += 3)
                    GL.Vertex3(kPart2List[i].easting, kPart2List[i].northing, 0);
                GL.End();
            }

            //GL.PointSize(12.0f);
            //GL.Begin(PrimitiveType.Points);
            //GL.Color3(0.95f, 0.73f, 1.0f);
            //GL.Vertex3(inClosestTurnPt.closePt.easting, inClosestTurnPt.closePt.northing, 0);
            //GL.Color3(0.395f, 0.925f, 0.30f);
            //GL.Vertex3(outClosestTurnPt.closePt.easting, outClosestTurnPt.closePt.northing, 0);
            //GL.End();
            //GL.PointSize(1.0f);

            //if (nextCurve != null)
            //{
            //    GL.Begin(PrimitiveType.Points);
            //    GL.Color3(0.95f, 0.41f, 0.980f);
            //    for (int i = 0; i < nextCurve.curList.Count; i++)
            //    {
            //        GL.Vertex3(nextCurve.curList[i].easting, nextCurve.curList[i].northing, 0);
            //    }
            //    GL.End();
            //}

            //if (ytList2?.Count > 0)
            //{
            //    GL.PointSize(mf.ABLine.lineWidth + 2);
            //    GL.Color3(0.3f, 0.941f, 0.980f);
            //    GL.Begin(PrimitiveType.Points);
            //    for (int i = 0; i < ytList2.Count; i++)
            //    {
            //        GL.Vertex3(ytList2[i].easting, ytList2[i].northing, 0);
            //    }
            //    GL.End();
            //}
        }

        /// <summary>
        /// Rebuilds the uturn after a nudge operation to reflect the new track position.
        /// </summary>
        public void RebuildAfterNudge()
        {
            // Only rebuild if a uturn is currently active
            if (!isYouTurnBtnOn)
                return;

            // Clear existing uturn path
            ytList?.Clear();

            // Rebuild
            ResetCreatedYouTurn();
        }

        public class CClose
        {
            public vec3 closePt = new vec3();
            public int turnLineNum;
            public int turnLineIndex;
            public double turnLineHeading;
            public int curveIndex;

            public CClose()
            {
                closePt = new vec3();
                turnLineNum = -1;
                turnLineIndex = -1;
                turnLineHeading = -1;
                curveIndex = -1;
            }

            public CClose(CClose _clo)
            {
                closePt = new vec3(_clo.closePt);
                turnLineNum = _clo.turnLineNum;
                turnLineIndex = _clo.turnLineIndex;
                turnLineHeading = _clo.turnLineHeading;
                curveIndex = _clo.curveIndex;
            }
        }
    }
}