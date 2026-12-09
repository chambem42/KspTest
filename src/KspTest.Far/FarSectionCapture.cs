using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace KspTest
{
    /// <summary>
    /// The force each part's voxel sections contribute to a FAR prediction, which FAR only sums: while armed, every
    /// SimulatedForceContext.ApplyForce call on the main thread is bracketed and the change in its FARCenterQuery's
    /// total force is added to that section's part, with the local velocity the prediction gave it.
    /// </summary>
    public static class FarSectionCapture
    {
        private static Harmony _harmony;
        private static bool _armed;
        private static FieldInfo _center, _force, _torque, _aeroModule;

        public sealed class PartForce
        {
            public Vector3d Force;
            /// <summary>The change in the query's torque about the world origin (FARCenterQuery.torque).</summary>
            public Vector3d Torque;
            public Vector3 LocalVel;
            public int Calls;
        }

        public static readonly Dictionary<Part, PartForce> Parts = new Dictionary<Part, PartForce>();

        /// <summary>Each wing's force from its last PrecomputeCenterOfLift call while armed (the pass a prediction
        /// accumulates), with how many calls it had.</summary>
        public static readonly Dictionary<PartModule, (Vector3d force, int calls)> Wings = new Dictionary<PartModule, (Vector3d, int)>();

        /// <summary>Each wing's torque (about the world origin, as FARCenterQuery.torque) from the same last call: the
        /// change it made to the query it was given, so the force where the call put it.</summary>
        public static readonly Dictionary<PartModule, Vector3d> WingTorques = new Dictionary<PartModule, Vector3d>();

        public static bool EnsurePatched()
        {
            if (_harmony != null) return true;
            Type ctx = Reflect.FindType("FerramAerospaceResearch.FARAeroComponents.SimulatedForceContext");
            Type query = Reflect.FindType("ferram4.FARCenterQuery");
            Type pd = Reflect.FindType("FerramAerospaceResearch.FARAeroComponents.FARAeroSection+PartData");
            MethodInfo apply = ctx?.GetMethod("ApplyForce", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            _center = ctx?.GetField("center", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            _force = query?.GetField("force");
            _torque = query?.GetField("torque");
            _aeroModule = pd?.GetField("aeroModule");
            if (apply == null || _center == null || _force == null || _aeroModule == null) return false;
            _harmony = new Harmony("KspTest.FarSectionCapture");
            _harmony.Patch(apply, new HarmonyMethod(typeof(FarSectionCapture), nameof(Prefix)),
                           new HarmonyMethod(typeof(FarSectionCapture), nameof(Postfix)));
            Type wing = Reflect.FindType("ferram4.FARWingAerodynamicModel");
            // a FAR whose prediction solves its wings itself (FARVesselAero's selective passes) takes each wing's force
            // from PredictionForce and adds it to the centre query later, so PrecomputeCenterOfLift is not called there:
            // the wing's last force (the one the solve adds) and its torque at the point it is added at, taken from that
            MethodInfo predictionForce = wing.GetMethod("PredictionForce", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (predictionForce != null && predictionForce.ReturnType == typeof(bool))
                _harmony.Patch(predictionForce, postfix: new HarmonyMethod(typeof(FarSectionCapture), nameof(PredictionForcePostfix)));
            else
                foreach (MethodInfo m in wing.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    if (m.Name == "PrecomputeCenterOfLift" && m.ReturnType == typeof(Vector3d) && m.DeclaringType == wing)
                        _harmony.Patch(m, new HarmonyMethod(typeof(FarSectionCapture), nameof(WingPrefix)),
                                       new HarmonyMethod(typeof(FarSectionCapture), nameof(WingPostfix)));
            return true;
        }

        // Only the thread that armed it is captured: background cache fills evaluate snapshots on worker threads at the
        // same time, and their sections' forces landed in the capture (and in its dictionaries, unsynchronized).
        private static int _armedThread;

        private static bool Capturing => _armed && System.Threading.Thread.CurrentThread.ManagedThreadId == _armedThread;

        public static void Arm() { Parts.Clear(); Wings.Clear(); WingTorques.Clear(); _armedThread = System.Threading.Thread.CurrentThread.ManagedThreadId; _armed = true; }
        public static void Disarm() => _armed = false;

        private static void WingPrefix(object[] __args, out Vector3d __state)
        {
            __state = Vector3d.zero;
            object q = Capturing && __args.Length > 3 ? __args[3] : null;
            if (q != null && _torque != null)
                __state = (Vector3d)_torque.GetValue(q);
        }

        private static void WingPostfix(PartModule __instance, Vector3d __result, object[] __args, Vector3d __state)
        {
            if (!Capturing) return;
            Wings.TryGetValue(__instance, out var w);
            Wings[__instance] = (__result, w.calls + 1);
            object q = __args.Length > 3 ? __args[3] : null;
            if (q != null && _torque != null)
                WingTorques[__instance] = (Vector3d)_torque.GetValue(q) - __state;
        }

        // the force a pass took replaces the one before it: a wing the last pass skipped keeps its earlier force, which is
        // the one the solve adds (a call that failed adds nothing: zero). calls counts every call. PrecomputeCenterOfLift
        // goes through PredictionForce too, so this sees every path
        private static void PredictionForcePostfix(PartModule __instance, bool __result, ref Vector3d force, ref Vector3d at)
        {
            if (!Capturing) return;
            Wings.TryGetValue(__instance, out var w);
            Vector3d f = __result ? force : Vector3d.zero;
            Wings[__instance] = (f, w.calls + 1);
            WingTorques[__instance] = __result ? Vector3d.Cross(at, force) : Vector3d.zero;
        }

        private static void Prefix(object __instance, out Vector3d[] __state)
        {
            __state = null;
            if (!Capturing) return;
            object center = _center.GetValue(__instance);
            if (center != null)
                __state = new[] { (Vector3d)_force.GetValue(center), _torque != null ? (Vector3d)_torque.GetValue(center) : Vector3d.zero };
        }

        private static void Postfix(object __instance, object[] __args, Vector3d[] __state)
        {
            if (!Capturing || __state == null) return;
            object center = _center.GetValue(__instance);
            if (center == null) return;
            Vector3d delta = (Vector3d)_force.GetValue(center) - __state[0];
            Vector3d deltaTorque = _torque != null ? (Vector3d)_torque.GetValue(center) - __state[1] : Vector3d.zero;
            var module = _aeroModule.GetValue(__args[0]) as PartModule;
            Part part = module != null ? module.part : null;
            if (part == null) return;
            if (!Parts.TryGetValue(part, out PartForce pf)) Parts[part] = pf = new PartForce { LocalVel = (Vector3)__args[1] };
            pf.Force += delta;
            pf.Torque += deltaTorque;
            pf.Calls++;
        }
    }
}
