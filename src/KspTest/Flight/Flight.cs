using System;
using System.Collections.Generic;
using System.Collections;
using UnityEngine;
using ModuleWheels;

namespace KspTest
{
    /// <summary>Flight-scene helpers: telemetry, warp, pause, locks.</summary>
    public static class Flight
    {
        public static Vessel ActiveVessel => FlightGlobals.ActiveVessel;

        /// <summary>Nose-up pitch axis: the rotation taking the nose toward the roof.</summary>
        public static Vector3 PitchUpAxis(Vessel v)
        {
            Vector3 nose = v.ReferenceTransform.up, roof = -v.ReferenceTransform.forward;
            return Vector3.Cross(nose, roof).normalized;
        }

        public static double Altitude => ActiveVessel?.altitude ?? double.NaN;
        public static double RadarAltitude => ActiveVessel?.heightFromTerrain ?? double.NaN;
        public static double SurfaceSpeed => ActiveVessel?.srfSpeed ?? double.NaN;
        public static double OrbitalSpeed => ActiveVessel?.obt_speed ?? double.NaN;
        public static double Apoapsis => ActiveVessel?.orbit?.ApA ?? double.NaN;
        public static double Periapsis => ActiveVessel?.orbit?.PeA ?? double.NaN;
        public static double Inclination => ActiveVessel?.orbit?.inclination ?? double.NaN;
        public static bool Landed => ActiveVessel != null && ActiveVessel.LandedOrSplashed;
        public static bool InOrbit => ActiveVessel != null && ActiveVessel.situation == Vessel.Situations.ORBITING;
        public static bool Dead => ActiveVessel == null || ActiveVessel.state == Vessel.State.DEAD || ActiveVessel.rootPart == null;

        /// <summary>Angle of attack in degrees (velocity vs the reference transform forward axis).</summary>
        public static double AoA
        {
            get
            {
                var v = ActiveVessel;
                if (v == null || v.srfSpeed < 1) return double.NaN;
                var fwd = v.ReferenceTransform.up;
                var vel = v.srf_velocity.normalized;
                var up = v.ReferenceTransform.forward * -1f;   // vessel "top"
                double a = Vector3.Angle(fwd, vel);
                return Vector3.Dot(vel, up) < 0 ? a : -a;
            }
        }

        public static string Telemetry()
        {
            var v = ActiveVessel;
            if (v == null) return "no active vessel";
            return $"'{v.vesselName}' {v.situation} alt={v.altitude:F0}m srf={v.srfSpeed:F1}m/s obt={v.obt_speed:F1}m/s Ap={v.orbit?.ApA:F0} Pe={v.orbit?.PeA:F0} inc={v.orbit?.inclination:F2} mass={v.totalMass:F2}t";
        }

        /// <summary>
        /// Stock's "Ignore Max Temperature" cheat: parts over their limit stay on the vessel instead of exploding,
        /// so a telemetry log shows how far past 100 % they go (the editor analysis keeps them too). The runner's
        /// cleanup switches it back off after every test.
        /// </summary>
        public static void IgnoreMaxTemperature(bool on)
        {
            if (CheatOptions.IgnoreMaxTemperature == on) return;
            CheatOptions.IgnoreMaxTemperature = on;
            Log.Info("cheat IgnoreMaxTemperature = " + on);
        }

        /// <summary>
        /// The vehicle's angle in the frame stock's solar occlusion judges its rectangles in: OcclusionData.Update
        /// projects through Quaternion.FromToRotation(sunDir, Vector3.up) and reads x/z, so this is the lateral axis's
        /// in-plane angle there, folded to 0..90 (the axis-aligned rectangles repeat every quarter turn; 0 = tight).
        /// It turns with the planet's azimuth in world coordinates, not with the vessel or the sun.
        /// </summary>
        public static double SolarFrameAngle(Vessel v)
        {
            if (v?.ReferenceTransform == null || Planetarium.fetch?.Sun == null) return double.NaN;
            Vector3 sun = (Vector3)(Planetarium.fetch.Sun.position - v.CoMD).normalized;
            Vector3 lateral = Vector3.ProjectOnPlane(v.ReferenceTransform.right, sun);
            if (lateral.sqrMagnitude < 1e-6f) return double.NaN;
            Vector3 f = Quaternion.FromToRotation(sun, Vector3.up) * lateral.normalized;
            double deg = Math.Atan2(f.z, f.x) * 180.0 / Math.PI;
            deg = Math.Abs(deg) % 180.0;
            return deg > 90.0 ? 180.0 - deg : deg;
        }

        /// <summary>Stock's "Infinite Propellant" cheat (engines and RCS draw nothing); the runner's cleanup switches it back off.</summary>
        public static void InfinitePropellant(bool on)
        {
            if (CheatOptions.InfinitePropellant == on) return;
            CheatOptions.InfinitePropellant = on;
            Log.Info("cheat InfinitePropellant = " + on);
        }

        /// <summary>
        /// Puts the active vessel on an orbit around its body (the stock "Set Orbit" cheat, FlightGlobals.SetShipOrbit):
        /// periapsis and apoapsis altitudes in m, starting at the apoapsis. Works from the ground; the vessel goes on
        /// rails there and comes off them as usual.
        /// </summary>
        public static void SetOrbit(double peAltM, double apAltM, double inclinationDeg = 0, double lanDeg = 0, double argPeDeg = 0)
        {
            var v = ActiveVessel; var body = v.mainBody;
            double rp = body.Radius + peAltM, ra = body.Radius + apAltM;
            double sma = 0.5 * (rp + ra), ecc = (ra - rp) / (ra + rp);
            double period = 2 * Math.PI * Math.Sqrt(sma * sma * sma / body.gravParameter);
            Log.Info($"set orbit {body.bodyName} Pe {peAltM / 1000:F1} km Ap {apAltM / 1000:F1} km inc {inclinationDeg} (sma {sma:F0} ecc {ecc:F4}), at apoapsis");
            FlightGlobals.fetch.SetShipOrbit(body.flightGlobalsIndex, ecc, sma, inclinationDeg, lanDeg, Math.PI, argPeDeg, period * 0.5);
        }

        /// <summary>
        /// Puts the active vessel on an orbit (periapsis/apoapsis altitudes, inclination, LAN, argument of periapsis,
        /// degrees) at the point where it descends through altM - the way HyperEdit places a vessel - so an entry can
        /// be aimed.
        /// </summary>
        public static void SetOrbitDescendingAt(double peAltM, double apAltM, double inclinationDeg, double lanDeg, double argPeDeg, double altM)
        {
            var v = ActiveVessel; var body = v.mainBody;
            double rp = body.Radius + peAltM, ra = body.Radius + apAltM, r = body.Radius + altM;
            double sma = 0.5 * (rp + ra), ecc = (ra - rp) / (ra + rp);
            double period = 2 * Math.PI * Math.Sqrt(sma * sma * sma / body.gravParameter);
            double cosNu = Math.Max(-1, Math.Min(1, (sma * (1 - ecc * ecc) / r - 1) / ecc));
            double nu = 2 * Math.PI - Math.Acos(cosNu);   // the descending half, heading for periapsis
            double E = 2 * Math.Atan(Math.Sqrt((1 - ecc) / (1 + ecc)) * Math.Tan(nu / 2));
            double M = E - ecc * Math.Sin(E);
            if (M < 0) M += 2 * Math.PI;
            FlightGlobals.fetch.SetShipOrbit(body.flightGlobalsIndex, ecc, sma, inclinationDeg, lanDeg, M, argPeDeg, M / (2 * Math.PI) * period);
        }

        /// <summary>
        /// Puts the active vessel on an orbit (apsis altitudes, inclination, LAN, argument of periapsis in degrees) at a
        /// mean anomaly (radians) now - HyperEdit's orbit editor.
        /// </summary>
        public static void SetOrbitAtMeanAnomaly(double peAltM, double apAltM, double inclinationDeg, double lanDeg, double argPeDeg, double meanAnomalyRad)
        {
            var v = ActiveVessel; var body = v.mainBody;
            double rp = body.Radius + peAltM, ra = body.Radius + apAltM;
            double sma = 0.5 * (rp + ra), ecc = (ra - rp) / (ra + rp);
            double period = 2 * Math.PI * Math.Sqrt(sma * sma * sma / body.gravParameter);
            double M = meanAnomalyRad % (2 * Math.PI);
            if (M < 0) M += 2 * Math.PI;
            FlightGlobals.fetch.SetShipOrbit(body.flightGlobalsIndex, ecc, sma, inclinationDeg, lanDeg, M, argPeDeg, M / (2 * Math.PI) * period);
        }

        /// <summary>
        /// Turns the active vessel so its control point's nose sits aoaDeg above its surface velocity with the wings
        /// level - the attitude a descent profile holds. Placing a vessel on a new orbit keeps its old orientation,
        /// which against the new velocity can be anything (an SSTO came out at -127 deg AoA and spent 20 s slewing).
        /// </summary>
        public static void PointAtAoA(double aoaDeg)
        {
            var v = ActiveVessel;
            v.SetRotation(AoARotation(v, aoaDeg));
        }

        /// <summary>
        /// <see cref="PointAtAoA"/> against a given surface velocity direction and local up (world) instead of the
        /// vessel's own - for a vessel being placed, whose own velocity is not yet the one it will fly with.
        /// </summary>
        public static void PointAtAoA(double aoaDeg, Vector3d velDir, Vector3d up)
        {
            var v = ActiveVessel;
            v.SetRotation(AoARotation(v, aoaDeg, velDir, up));
        }

        /// <summary>
        /// Holds the attitude of <see cref="PointAtAoA"/> without teleporting: every part's angular velocity is set to
        /// turn the vessel by `gain` of its remaining error over the next physics frame. Vessel.SetRotation puts every
        /// part back at its as-built pose relative to the root, undoing the joints' flex, so a light wing under a large
        /// load accelerates away from the fuselage again within every frame and flies at another angle than the vessel;
        /// steering leaves the flex to settle. Returns the remaining error (deg).
        /// </summary>
        public static double SteerToAoA(double aoaDeg, double gain = 0.5)
        {
            var v = ActiveVessel;
            Quaternion error = AoARotation(v, aoaDeg) * Quaternion.Inverse(v.transform.rotation);
            error.ToAngleAxis(out float angle, out Vector3 axis);
            if (angle > 180f) angle -= 360f;
            if (float.IsNaN(axis.x) || Mathf.Abs(angle) < 1e-6f)
                axis = Vector3.zero;
            Vector3 omega = axis * (angle * Mathf.Deg2Rad * (float)gain / TimeWarp.fixedDeltaTime);
            foreach (Part p in v.parts)
                if (p.Rigidbody != null)
                    p.Rigidbody.angularVelocity = omega;
            return Mathf.Abs(angle);
        }

        /// <summary>
        /// The torque (kN m, world, about the rigidbodies' mass center) the last <see cref="TorqueHoldAoA"/> applied:
        /// held steady, minus the vessel's own net torque - what an equilibrium leaves at zero.
        /// </summary>
        public static Vector3 LastHoldTorque;

        /// <summary>
        /// Holds the attitude of <see cref="PointAtAoA"/> the way a rigid body would be turned: a damped angular
        /// acceleration toward the target (natural frequency wn rad/s, critically damped against the vessel's mass-
        /// weighted angular velocity), given to every part as the force m (alpha x r) about the vessel's CoM plus the
        /// same angular acceleration on its own rotation. Those forces sum to no net force and load no joint, so the
        /// flex is left to the air. Returns the remaining error (deg).
        /// </summary>
        /// <remarks>
        /// rootOnly: the same angular acceleration's torque (the vessel's inertia about its mass center times it) given
        /// to the root part alone, the joints carrying it to the rest as a real control moment would be. The per-part
        /// forces need the solver to keep every joint exactly unloaded, which across a large mass ratio (light wing
        /// panels on heavy tanks) it does not: the remainder shakes the light parts.
        /// </remarks>
        /// <param name="liftDir">world direction the lift is to lean toward (the belly's normal, projected off the
        /// velocity): local up by default; tilted about the velocity it banks the vessel</param>
        public static double TorqueHoldAoA(double aoaDeg, double wn = 15, bool rootOnly = false, Vector3d? liftDir = null)
        {
            var v = ActiveVessel;
            Quaternion target = liftDir.HasValue
                ? AoARotation(v, aoaDeg, v.srf_velocity.sqrMagnitude > 1 ? v.srf_velocity.normalized : v.obt_velocity.normalized, liftDir.Value)
                : AoARotation(v, aoaDeg);
            Vector3 omegaTarget = TargetRate(v, target);
            Quaternion error = target * Quaternion.Inverse(v.transform.rotation);
            error.ToAngleAxis(out float angle, out Vector3 axis);
            if (angle > 180f) angle -= 360f;
            if (float.IsNaN(axis.x) || Mathf.Abs(angle) < 1e-6f)
                axis = Vector3.zero;
            Vector3 theta = axis * (angle * Mathf.Deg2Rad);
            Vector3 omega = Vector3.zero;
            // each rigidbody once: a physicsless part's Rigidbody is its parent's. Pushed once per part, Concorde's three
            // gear legs pushed their heavy fuel tanks twice and counted them twice in the rate and CoM (490 t of
            // rigidbodies for a 170 t craft): it turned 3.5x as hard as asked, flipping its rate every frame and growing
            // until the 1 deg teleport
            List<Rigidbody> rbs = Rigidbodies(v);
            // The rigidbodies' own mass center: the forces below sum to zero only about it (KSP's vessel.CoM is
            // computed differently and is off by enough to push the whole vessel).
            Vector3 com = Vector3.zero;
            float mass = 0;
            foreach (Rigidbody rb in rbs)
            {
                omega += rb.angularVelocity * rb.mass;
                com += rb.worldCenterOfMass * rb.mass;
                mass += rb.mass;
            }
            if (mass <= 0) return Mathf.Abs(angle);
            omega /= mass;
            com /= mass;
            Vector3 body = RigidBodyRate(rbs, com, mass);
            // Damped against the vessel's rigid-body rate (its angular momentum over its inertia), not the parts' own
            // rates averaged, which also count parts turning against each other as the structure flexes. And against the
            // rate the attitude itself turns at (the velocity's, as the path curves), not against turning at all: that
            // left the hold 2 rate / wn behind a turning target (0.5 deg at wn 15 on a 737 falling at zero lift).
            Vector3 alpha = (float)(wn * wn) * theta - (float)(2 * wn) * (body - omegaTarget);
            Vector3 torque = Vector3.zero;
            foreach (Rigidbody rb in rbs)
            {
                Vector3 r = rb.worldCenterOfMass - com, f = Vector3.Cross(alpha, r) * rb.mass;
                if (!rootOnly)
                {
                    rb.AddForce(f, ForceMode.Force);
                    rb.AddTorque(alpha, ForceMode.Acceleration);
                }
                Quaternion q = rb.rotation * rb.inertiaTensorRotation;
                torque += Vector3.Cross(r, f) + q * Vector3.Scale(rb.inertiaTensor, Quaternion.Inverse(q) * alpha);
            }
            if (rootOnly && v.rootPart != null && v.rootPart.Rigidbody != null)
                v.rootPart.Rigidbody.AddTorque(torque, ForceMode.Force);
            LastHoldTorque = torque;
            if (HoldTrace != null)
            {
                // pitch components (deg, deg/s, deg/s^2): the error, the commanded acceleration, the mass-weighted rate the
                // hold damps, the root's rate, and the part turning farthest from the mass-weighted rate
                Vector3 pa = PitchUpAxis(v);
                Part worst = null;
                float worstDev = 0;
                foreach (Part p in v.parts)
                {
                    if (p.Rigidbody == null) continue;
                    float dev = Mathf.Abs(Vector3.Dot(p.Rigidbody.angularVelocity - omega, pa));
                    if (dev > worstDev) { worstDev = dev; worst = p; }
                }
                float rootRate = v.rootPart != null && v.rootPart.Rigidbody != null ? Vector3.Dot(v.rootPart.Rigidbody.angularVelocity, pa) : float.NaN;
                HoldTrace.Add(string.Join(",", Time.frameCount, (Vector3.Dot(theta, pa) * Mathf.Rad2Deg).ToString("G5"),
                                          (Vector3.Dot(alpha, pa) * Mathf.Rad2Deg).ToString("G5"), (Vector3.Dot(omega, pa) * Mathf.Rad2Deg).ToString("G5"), (Vector3.Dot(body, pa) * Mathf.Rad2Deg).ToString("G5"),
                                          (Vector3.Dot(omegaTarget, pa) * Mathf.Rad2Deg).ToString("G5"), (rootRate * Mathf.Rad2Deg).ToString("G5"),
                                          worst != null ? worst.partInfo.name : "", worst != null ? worst.Rigidbody.mass.ToString("G4") : "",
                                          (worstDev * Mathf.Rad2Deg).ToString("G5"), mass.ToString("G6"), v.parts.FindAll(p => p.Rigidbody != null).Count,
                                          rbs.Count, v.GetTotalMass().ToString("G6")));
            }
            return Mathf.Abs(angle);
        }

        /// <summary>When set, each torque hold frame's pitch terms (see TorqueHoldAoA): frame, error, commanded
        /// acceleration, mass-weighted rate, rigid-body rate, target rate, root rate, the part farthest from the mass-weighted rate, its
        /// mass and its deviation, the rigidbodies' mass, parts with a rigidbody, distinct rigidbodies, the vessel's mass</summary>
        public static List<string> HoldTrace;

        /// <summary>
        /// The vessel's rigid-body angular velocity (rad/s, world): its angular momentum about its mass center (each
        /// part's own spin plus its mass times r x v) through the inverse of its inertia tensor there.
        /// </summary>
        private static Vector3 RigidBodyRate(List<Rigidbody> rbs, Vector3 com, float mass)
        {
            Vector3 vcom = Vector3.zero;
            foreach (Rigidbody rb in rbs)
                vcom += rb.velocity * rb.mass;
            vcom /= mass;
            Vector3 l = Vector3.zero;
            double ixx = 0, iyy = 0, izz = 0, ixy = 0, ixz = 0, iyz = 0;
            foreach (Rigidbody rb in rbs)
            {
                Quaternion q = rb.rotation * rb.inertiaTensorRotation;
                Vector3 d = rb.inertiaTensor, r = rb.worldCenterOfMass - com;
                l += q * Vector3.Scale(d, Quaternion.Inverse(q) * rb.angularVelocity) + rb.mass * Vector3.Cross(r, rb.velocity - vcom);
                // the part's own inertia turned into the world, R diag(d) R^T, plus m (r.r E - r r^T)
                Vector3 ex = q * Vector3.right, ey = q * Vector3.up, ez = q * Vector3.forward;
                double m = rb.mass, rr = r.sqrMagnitude;
                ixx += d.x * ex.x * ex.x + d.y * ey.x * ey.x + d.z * ez.x * ez.x + m * (rr - r.x * r.x);
                iyy += d.x * ex.y * ex.y + d.y * ey.y * ey.y + d.z * ez.y * ez.y + m * (rr - r.y * r.y);
                izz += d.x * ex.z * ex.z + d.y * ey.z * ey.z + d.z * ez.z * ez.z + m * (rr - r.z * r.z);
                ixy += d.x * ex.x * ex.y + d.y * ey.x * ey.y + d.z * ez.x * ez.y - m * r.x * r.y;
                ixz += d.x * ex.x * ex.z + d.y * ey.x * ey.z + d.z * ez.x * ez.z - m * r.x * r.z;
                iyz += d.x * ex.y * ex.z + d.y * ey.y * ey.z + d.z * ez.y * ez.z - m * r.y * r.z;
            }
            // the symmetric 3x3 inverse by cofactors
            double c00 = iyy * izz - iyz * iyz, c01 = ixz * iyz - ixy * izz, c02 = ixy * iyz - ixz * iyy;
            double det = ixx * c00 + ixy * c01 + ixz * c02;
            if (!(Math.Abs(det) > 1e-12)) return Vector3.zero;
            double c11 = ixx * izz - ixz * ixz, c12 = ixy * ixz - ixx * iyz, c22 = ixx * iyy - ixy * ixy;
            return new Vector3((float)((c00 * l.x + c01 * l.y + c02 * l.z) / det),
                               (float)((c01 * l.x + c11 * l.y + c12 * l.z) / det),
                               (float)((c02 * l.x + c12 * l.y + c22 * l.z) / det));
        }

        private static readonly List<Rigidbody> holdRbs = new List<Rigidbody>();
        private static readonly HashSet<Rigidbody> holdRbSet = new HashSet<Rigidbody>();

        /// <summary>The vessel's rigidbodies, each once (reused list)</summary>
        private static List<Rigidbody> Rigidbodies(Vessel v)
        {
            holdRbs.Clear();
            holdRbSet.Clear();
            foreach (Part p in v.parts)
                if (p.Rigidbody != null && holdRbSet.Add(p.Rigidbody))
                    holdRbs.Add(p.Rigidbody);
            return holdRbs;
        }

        private static Quaternion lastHoldTarget;
        private static double lastHoldUT = double.NaN;
        private static Guid lastHoldVessel;

        /// <summary>
        /// The rate (rad/s, world) the hold's target attitude turns at, from its change since the last physics frame's: zero
        /// on a new vessel, after a gap, or where the target jumped (a new angle of attack, more than 1 deg in a frame).
        /// </summary>
        private static Vector3 TargetRate(Vessel v, Quaternion target)
        {
            double ut = Planetarium.GetUniversalTime();
            Vector3 rate = Vector3.zero;
            double dt = ut - lastHoldUT;
            if (v.id == lastHoldVessel && dt > 0 && dt < 0.1)
            {
                (target * Quaternion.Inverse(lastHoldTarget)).ToAngleAxis(out float angle, out Vector3 axis);
                if (angle > 180f) angle -= 360f;
                if (!float.IsNaN(axis.x) && Mathf.Abs(angle) > 1e-6f && Mathf.Abs(angle) < 1f)
                    rate = axis * (angle * Mathf.Deg2Rad / (float)dt);
            }
            lastHoldTarget = target;
            lastHoldUT = ut;
            lastHoldVessel = v.id;
            return rate;
        }

        /// <summary>How far (deg) the vessel is from the attitude of <see cref="PointAtAoA"/>.</summary>
        public static double AttitudeErrorDeg(double aoaDeg)
        {
            var v = ActiveVessel;
            return Quaternion.Angle(AoARotation(v, aoaDeg), v.transform.rotation);
        }

        // The vessel rotation that puts its control point's nose aoaDeg above the surface velocity, wings level.
        private static Quaternion AoARotation(Vessel v, double aoaDeg) =>
            AoARotation(v, aoaDeg, v.srf_velocity.sqrMagnitude > 1 ? v.srf_velocity.normalized : v.obt_velocity.normalized,
                        (v.GetWorldPos3D() - v.mainBody.position).normalized);

        private static Quaternion AoARotation(Vessel v, double aoaDeg, Vector3d vel, Vector3d up)
        {
            vel = vel.normalized;
            Vector3d liftUp = Vector3d.Exclude(vel, up).normalized;
            double a = aoaDeg * Math.PI / 180;
            Vector3 nose = (Vector3)(vel * Math.Cos(a) + liftUp * Math.Sin(a));
            Vector3 belly = (Vector3)(-(liftUp * Math.Cos(a) - vel * Math.Sin(a)));
            // The control point: its up is the nose and its forward the belly.
            Quaternion refRot = Quaternion.LookRotation(belly, nose);
            Quaternion localRef = Quaternion.Inverse(v.transform.rotation) * v.ReferenceTransform.rotation;
            return refRot * Quaternion.Inverse(localRef);
        }

        /// <summary>Mean anomaly (radians) of a true anomaly (degrees) on an orbit of eccentricity ecc.</summary>
        public static double MeanAnomalyOf(double trueAnomalyDeg, double ecc)
        {
            double nu = trueAnomalyDeg * Math.PI / 180;
            double E = 2 * Math.Atan(Math.Sqrt((1 - ecc) / (1 + ecc)) * Math.Tan(nu / 2));
            double M = E - ecc * Math.Sin(E);
            return M < 0 ? M + 2 * Math.PI : M;
        }

        /// <summary>True anomaly (deg) at which an orbit with these apsides descends through altM.</summary>
        public static double DescendingTrueAnomalyDeg(CelestialBody body, double peAltM, double apAltM, double altM)
        {
            double rp = body.Radius + peAltM, ra = body.Radius + apAltM, r = body.Radius + altM;
            double sma = 0.5 * (rp + ra), ecc = (ra - rp) / (ra + rp);
            double cosNu = Math.Max(-1, Math.Min(1, (sma * (1 - ecc * ecc) / r - 1) / ecc));
            return 360.0 - Math.Acos(cosNu) * 180.0 / Math.PI;
        }

        public static void Unpause()
        {
            if (FlightDriver.Pause) FlightDriver.SetPause(false);
        }

        public static void ClearLocks()
        {
            InputLockManager.ClearControlLocks();
        }

        /// <summary>
        /// On-rails warp by index into TimeWarp.fetch.warpRates (0 = 1x). Note KSP allows this on the
        /// pad, which packs the vessel and locks staging/throttle (TimeWarpLock) - use PhysicsWarp there.
        /// </summary>
        public static void Warp(int rateIndex)
        {
            Log.Info("warp index " + rateIndex);
            if (rateIndex > 0) TimeWarp.fetch.Mode = TimeWarp.Modes.HIGH;
            TimeWarp.SetRate(rateIndex, true, false);
        }

        /// <summary>Physics warp (1-4x, index into physicsWarpRates); the vessel keeps simulating and controls stay live.</summary>
        public static void PhysicsWarp(int rateIndex)
        {
            Log.Info("physics warp index " + rateIndex);
            TimeWarp.fetch.Mode = TimeWarp.Modes.LOW;
            TimeWarp.SetRate(rateIndex, true, false);
        }

        /// <summary>Physics warp by rate (e.g. 4 for 4x): picks the physicsWarpRates step nearest the rate, whatever a warp mod put in the table.</summary>
        public static void PhysicsWarpRate(double rate)
        {
            float[] rates = TimeWarp.fetch.physicsWarpRates;
            // Stock's table stops at 4x. BetterTimeWarp only swaps this same array for one of its presets, so
            // do the same: a table that ends at the rate asked for (BetterTimeWarp puts its own back next flight).
            if (rate > rates[rates.Length - 1] * 1.05)
            {
                rates = new float[rates.Length];
                for (int i = 0; i < rates.Length; ++i) rates[i] = i == 0 ? 1f : (float)(rate * Math.Pow(0.5, rates.Length - 1 - i));
                TimeWarp.fetch.physicsWarpRates = rates;
            }
            int best = 0;
            for (int i = 1; i < rates.Length; ++i)
                if (System.Math.Abs(rates[i] - rate) < System.Math.Abs(rates[best] - rate)) best = i;
            Log.Info($"physics warp {rate}x -> index {best} ({rates[best]}x) of [{string.Join(",", rates)}]");
            PhysicsWarp(best);
        }

        public static void WarpOff()
        {
            TimeWarp.SetRate(0, true, false);
        }

        /// <summary>
        /// Custom waypoints (shown by stock and Waypoint Manager) on the KSC runway and on its extended centerline
        /// before it, for an approach in the runway's direction: "RWY" at the runway spawn point (its start, facing
        /// down the runway), and "RWY -n km" n km before it, at the height a glideslope of glideDeg gives. Returns the
        /// runway heading (deg), NaN without a runway. Flight scene only.
        /// </summary>
        public static double AddRunwayWaypoints(double[] distancesKm, double glideDeg, System.Collections.Generic.List<string> added)
        {
            var facility = PSystemSetup.Instance?.GetSpaceCenterFacility("Runway");
            var spawn = facility?.GetSpawnPoint("Runway");
            if (spawn == null || ScenarioCustomWaypoints.Instance == null) return double.NaN;
            spawn.GetSpawnPointLatLonAlt(out double lat, out double lon, out double alt);
            CelestialBody body = FlightGlobals.GetHomeBody();
            Transform t = spawn.GetSpawnPointTransform();
            // down the runway: whichever of the spawn point's axes lies flattest along the ground
            Vector3d up = body.GetSurfaceNVector(lat, lon);
            Vector3d north = Vector3d.Exclude(up, body.transform.up).normalized;
            Vector3d east = Vector3d.Cross(up, north).normalized;
            Vector3d dir = Math.Abs(Vector3d.Dot(t.forward, up)) < Math.Abs(Vector3d.Dot(t.up, up)) ? (Vector3d)t.forward : (Vector3d)t.up;
            dir = Vector3d.Exclude(up, dir).normalized;
            double heading = (Math.Atan2(Vector3d.Dot(dir, east), Vector3d.Dot(dir, north)) * 180 / Math.PI + 360) % 360;
            double r = body.Radius, d2r = Math.PI / 180;
            Action<string, double, double, double> add = (name, la, lo, al) =>
            {
                var wp = new FinePrint.Waypoint { name = name, celestialName = body.name, latitude = la, longitude = lo, altitude = al };
                ScenarioCustomWaypoints.AddWaypoint(wp);
                added?.Add($"{name}: {la:F5}, {lo:F5}, {al:F0} m");
            };
            add("RWY", lat, lon, alt);
            foreach (double km in distancesKm)
            {
                double d = km * 1000;
                double la = lat - d * Math.Cos(heading * d2r) / r / d2r;
                double lo = lon - d * Math.Sin(heading * d2r) / (r * Math.Cos(lat * d2r)) / d2r;
                add($"RWY -{km:0.#} km", la, lo, alt + d * Math.Tan(glideDeg * d2r));
            }
            Log.Info($"runway waypoints: heading {heading:F1} deg; " + string.Join("; ", added ?? new System.Collections.Generic.List<string>()));
            return heading;
        }

        // TimeControl's HyperWarpController (by reflection: TimeControl is optional), or null without it.
        private static object HyperWarpController() =>
            Reflect.TryFindType("TimeControl.HyperWarpController")?.GetProperty("Instance", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)?.GetValue(null, null);

        /// <summary>
        /// TimeControl's hyper-warp at a rate, with the physics step at physicsAccuracy x the default (1 = the 1x
        /// step, more physics frames per rendered frame instead): what it attempts, the machine sets what it gets.
        /// False without TimeControl or when it cannot hyper-warp now.
        /// </summary>
        public static bool HyperWarp(double rate, double physicsAccuracy = 1.0)
        {
            object hw = HyperWarpController();
            if (hw == null) return false;
            var t = hw.GetType();
            t.GetProperty("MaxAttemptedRate").SetValue(hw, (float)rate, null);
            t.GetProperty("PhysicsAccuracy").SetValue(hw, (float)physicsAccuracy, null);
            t.GetMethod("ActivateHyper", Type.EmptyTypes).Invoke(hw, null);
            bool on = (bool)t.GetProperty("IsHyperWarping").GetValue(hw, null);
            Log.Info($"hyper-warp {rate}x at physics accuracy {physicsAccuracy}: {(on ? "on" : "refused")}, time scale {Time.timeScale}, step {Time.fixedDeltaTime:F3} s");
            return on;
        }

        /// <summary> TimeControl's attempted hyper-warp rate, changed while hyper-warping (physics accuracy as it is). </summary>
        public static bool SetHyperWarpRate(double rate)
        {
            object hw = HyperWarpController();
            if (hw == null) return false;
            hw.GetType().GetProperty("MaxAttemptedRate").SetValue(hw, (float)rate, null);
            Log.Info($"hyper-warp rate {rate}x: time scale {Time.timeScale}, step {Time.fixedDeltaTime:F3} s");
            return true;
        }

        public static void HyperWarpOff()
        {
            object hw = HyperWarpController();
            hw?.GetType().GetMethod("DeactivateHyper", Type.EmptyTypes).Invoke(hw, null);
        }

        public static IEnumerator WarpTo(double ut, double timeoutSec = 600)
        {
            Log.Info($"warp to UT {ut:F0} (now {Planetarium.GetUniversalTime():F0})");
            TimeWarp.fetch.WarpTo(ut);
            yield return Wait.Until(() => Planetarium.GetUniversalTime() >= ut - 1 && TimeWarp.CurrentRateIndex == 0, timeoutSec, "warp to UT");
        }

        public static IEnumerator WarpSeconds(double gameSeconds, double timeoutSec = 600)
        {
            yield return WarpTo(Planetarium.GetUniversalTime() + gameSeconds, timeoutSec);
        }

        /// <summary>Fails the test if the vessel is gone/destroyed; use inside long waits.</summary>
        public static void AssertAlive()
        {
            if (Dead) throw new UITestFailure("vessel is dead or gone");
        }
    }
}
