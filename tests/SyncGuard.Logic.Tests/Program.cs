using System;
using System.Collections.Generic;
using System.Reflection;

namespace SyncGuard.Logic.Tests
{
    /// <summary>Minimal test runner: every public static void method named Test* in this assembly is a test.</summary>
    internal static class Program
    {
        private static int Main()
        {
            int passed = 0;
            var failures = new List<string>();
            foreach (Type type in typeof(Program).Assembly.GetTypes())
            {
                foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (!method.Name.StartsWith("Test", StringComparison.Ordinal) || method.GetParameters().Length != 0)
                    {
                        continue;
                    }

                    try
                    {
                        method.Invoke(null, null);
                        passed++;
                    }
                    catch (TargetInvocationException e)
                    {
                        failures.Add(type.Name + "." + method.Name + ": " + (e.InnerException?.Message ?? e.Message));
                    }
                }
            }

            foreach (string failure in failures)
            {
                Console.WriteLine("FAIL " + failure);
            }

            Console.WriteLine(passed + " passed, " + failures.Count + " failed");
            return failures.Count == 0 ? 0 : 1;
        }
    }

    internal static class Check
    {
        public static void Equal<T>(T expected, T actual, string what)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new InvalidOperationException(what + ": expected <" + expected + "> but was <" + actual + ">");
            }
        }

        public static void True(bool condition, string what)
        {
            if (!condition)
            {
                throw new InvalidOperationException(what);
            }
        }
    }
}
