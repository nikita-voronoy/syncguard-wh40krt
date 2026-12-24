using System;
using System.Reflection;
using System.Runtime.Serialization;
using Kingmaker.Controllers.Projectiles;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Entities.Base;
using Kingmaker.Utility;
using Kingmaker.Utility.Random;
using Kingmaker.Utility.StatefulRandom;

internal static partial class Program
{
    private static void ProjectileLaunch(Assembly mod)
    {
        Console.WriteLine("rng.projectile-launch/2");
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        Type fix = mod.GetType("SyncGuard.Fixes.ProjectileLocatorFix", true);
        Expect((string)fix.GetField("Id").GetRawConstantValue() == "rng.projectile-launch/2",
            "cannot negotiate with the old two-draw unit patch");
        bool installed = (bool)fix.GetMethod("Install").Invoke(null, null);
        if (typeof(Projectile).Module.ModuleVersionId != new Guid("fbec8826-6309-47cd-b032-e97bcf69ae4a"))
        {
            Expect(!installed, "unknown projectile code is left unpatched");
            return;
        }

        Expect(installed, "installs the starship hull and launch hooks together");
        if (!installed)
        {
            return;
        }

        // No Unity scene is running. Exercise the installed hooks around the game's
        // actual random stream, simulating the model-dependent call inside the view.
        MethodInfo active = fix.GetMethod("SetActive");
        MethodInfo launch = fix.GetMethod("AfterLaunch", hidden);
        MethodInfo before = fix.GetMethod("BeforeStarshipTarget", hidden);
        MethodInfo after = fix.GetMethod("AfterStarshipTarget", hidden);
        FieldInfo quiet = mod.GetType("SyncGuard.Diagnostics.Recorder", true).GetField("Quiet");
        int initialQuiet = (int)quiet.GetValue(null);
        var unit = (UnitEntity)FormatterServices.GetUninitializedObject(typeof(UnitEntity));
        var ship = (StarshipEntity)FormatterServices.GetUninitializedObject(typeof(StarshipEntity));
        unit.Proxy = new EntityServiceProxy("probe-unit") { Entity = unit };
        ship.Proxy = new EntityServiceProxy("probe-ship") { Entity = ship };
        var point = new TargetWrapper(default(UnityEngine.Vector3));
        var groundShot = new Projectile(null, point, point) { AimEntity = unit };
        var unitShot = new Projectile(null, point, new TargetWrapper(unit));
        var shipShot = new Projectile(null, point, new TargetWrapper(ship)) { AimEntity = unit };
        Expect(unitShot.Target.Entity == unit && shipShot.Target.Entity == ship, "probe targets resolve");

        StatefulRandom stream = PFStatefulRandom.Controllers.Projectiles;
        RandState saved = stream.State;
        try
        {
            stream.Seed(1234u);
            _ = stream.Range(-1f, 1f);
            RandState speedOnly = stream.State;
            _ = stream.Range(0, 3);
            RandState speedAndHull = stream.State;
            stream.State = speedOnly;

            void Launch(Projectile projectile, bool ran = true) =>
                launch.Invoke(null, new object[] { projectile, ran });

            object Hull(bool hasView, Exception error = null)
            {
                object[] args = { null, null };
                before.Invoke(null, args);
                if (hasView)
                {
                    _ = stream.Range(0, 3);
                }
                return after.Invoke(null, new[] { error, args[1] });
            }

            Launch(shipShot);
            Expect(stream.State.Equals(speedOnly), "no draw before session agreement");
            active.Invoke(null, new object[] { true });
            Launch(unitShot);
            Expect(stream.State.Equals(speedOnly), "unit locator uses Fx, no extra projectile draw");
            Launch(groundShot);
            Expect(stream.State.Equals(speedOnly), "point target with aim unit stays native");
            Launch(shipShot, false);
            Expect(stream.State.Equals(speedOnly), "a launch skipped by another mod reserves nothing");
            using (ContextData<DisableStatefulRandomContext>.Request())
            {
                Launch(shipShot);
            }
            Expect(stream.State.Equals(speedOnly), "isolated launch stays isolated");

            Hull(true);
            Expect(stream.State.Equals(speedOnly), "the visual hull draw is restored");
            Launch(shipShot);
            Expect(stream.State.Equals(speedAndHull), "a starship with a separate aim unit uses two draws");
            stream.State = speedOnly;
            Hull(false);
            Launch(shipShot);
            Hull(true);
            Expect(stream.State.Equals(speedAndHull), "a late hull view leaves the same projectile sequence");

            var error = new InvalidOperationException("probe");
            Expect(ReferenceEquals(Hull(true, error), error) && stream.State.Equals(speedAndHull)
                && (int)quiet.GetValue(null) == initialQuiet, "hull errors propagate after stream and recorder cleanup");
        }
        finally
        {
            active.Invoke(null, new object[] { false });
            stream.State = saved;
            quiet.SetValue(null, initialQuiet);
        }
    }
}
