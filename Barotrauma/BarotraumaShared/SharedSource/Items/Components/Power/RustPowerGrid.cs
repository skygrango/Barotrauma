
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Barotrauma.Items.Components;

namespace Barotrauma
{
    /// <summary>
    /// This class handles the FFI (Foreign Function Interface) between C# and the Rust power grid library.
    /// It defines the data structures for communication, P/Invoke signatures, and the main entry point.
    /// </summary>
    public static class RustPowerGrid
    {
        private const string RustLib = "barotrauma_power_grid";

        // ---------------- FFI Data Structures (must match Rust) ----------------

        [StructLayout(LayoutKind.Sequential)]
        public readonly struct FfiPowerRange
        {
            public readonly float Min;
            public readonly float Max;
            public readonly float ReactorMaxOutput;

            public FfiPowerRange(PowerRange range) 
            {
                Min = range.Min;
                Max = range.Max;
                ReactorMaxOutput = range.ReactorMaxOutput;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        public readonly struct FfiGridInput
        {
            public readonly int Id;
            public readonly float Load;

            public FfiGridInput(int id, float load)
            {
                Id = id;
                Load = load;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        public readonly struct FfiPowerSource
        {
            public readonly int GridId;
            public readonly int Priority;
            public readonly ulong ComponentId;
            public readonly FfiPowerRange MinMaxPower;

            public FfiPowerSource(int gridId, int priority, ulong componentId, PowerRange minMaxPower)
            {
                GridId = gridId;
                Priority = priority;
                ComponentId = componentId;
                MinMaxPower = new FfiPowerRange(minMaxPower);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct FfiGridResult
        {
            public int Id;
            public float Power;
            public float Voltage;
        }

        // ---------------- P/Invoke Signatures ----------------

        // Delegate for the C# -> Rust -> C# callback
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate float GetPowerOutputCallback(
            ulong componentId,
            float gridPower,
            float gridLoad,
            FfiPowerRange minMaxPower);

        // The imported Rust function
        [DllImport(RustLib, CallingConvention = CallingConvention.Cdecl)]
        private static extern void update_power_grids_rust(
            IntPtr gridsPtr,
            int gridCount,
            IntPtr sourcesPtr,
            int sourceCount,
            GetPowerOutputCallback getPowerOutputCallback,
            IntPtr resultsPtr);

        // ---------------- C# Logic ----------------

        private static readonly Dictionary<ulong, Powered> _componentMap = new Dictionary<ulong, Powered>();
        private static ulong _nextComponentId = 1;

        public static ulong RegisterComponent(Powered component)
        {
            ulong id = _nextComponentId++;
            _componentMap[id] = component;
            return id;
        }

        // This is the static method that Rust will call back into.
        [AOT.MonoPInvokeCallback(typeof(GetPowerOutputCallback))]
        private static float GetPowerOutput(ulong componentId, float gridPower, float gridLoad, FfiPowerRange minMaxPower)
        { 
            if (_componentMap.TryGetValue(componentId, out var component))
            {
                // This is a bit of a hack. The component doesn't know which connection is being queried.
                // For most components (Reactors, Batteries), this is fine as their output is independent of the specific connection.
                // We find the first valid power-out connection to pass to the method.
                Connection conn = component.powerOuts.FirstOrDefault(c => c.IsPower && c.Grid?.ID == component.powerIn?.Grid?.ID);
                if (conn != null)
                {
                    return component.GetConnectionPowerOut(conn, gridPower, new PowerRange(minMaxPower.Min, minMaxPower.Max, minMaxPower.ReactorMaxOutput), gridLoad);
                }
            }
            return 0.0f;
        }

        /// <summary>
        /// This method replaces the core logic of Powered.UpdatePower
        /// </summary>
        public static void UpdatePower_Rust(float deltaTime)
        {
            if (GameMain.GameSession != null && GameMain.GameSession.RoundEnding) return;

            // Apply voltage decay to all powered components (re-introduced from original C# logic)
            foreach (Powered powered in Powered.PoweredList)
            {
                powered.Voltage -= deltaTime;
            }

            Powered.UpdateGrids();

            var grids = new List<FfiGridInput>();
            var sources = new List<FfiPowerSource>();

            // 1. Prepare data for Rust
            foreach (GridInfo grid in Powered.Grids.Values)
            {
                grid.Power = 0;
                grid.Load = 0;

                // Calculate total load for the grid
                float totalLoad = 0;
                foreach (var conn in grid.Connections)
                {
                    foreach (var powered in conn.Item.GetComponents<Powered>())
                    {
                        if (powered.powerIn == conn && !powered.powerInIsPowerOut)
                        {
                            float currLoad = powered.GetCurrentPowerConsumption(conn);
                            if (currLoad >= 0)
                            {
                                if (powered.PoweredByTinkering) { currLoad = 0.0f; }
                                powered.CurrPowerConsumption = currLoad;
                                totalLoad += currLoad;
                            }
                        }
                    }
                }
                grid.Load = totalLoad;
                grids.Add(new FfiGridInput(grid.ID, grid.Load));

                // Pre-calculate MinMaxPower for each source group
                var sourceGroups = new Dictionary<PowerPriority, PowerRange>();
                foreach (var conn in grid.Connections)
                {
                    foreach (var powered in conn.Item.GetComponents<Powered>())
                    {
                        if (powered.GetCurrentPowerConsumption(conn) < 0) // It's a source
                        {
                            var priority = conn.Priority;
                            sourceGroups.TryGetValue(priority, out var currentRange);
                            sourceGroups[priority] = currentRange + powered.MinMaxPowerOut(conn, grid.Load);
                        }
                    }
                }
                
                // Add sources to the list
                foreach (var conn in grid.Connections)
                {
                    foreach (var powered in conn.Item.GetComponents<Powered>())
                    {
                        if (powered.GetCurrentPowerConsumption(conn) < 0) // It's a source
                        {
                            if (sourceGroups.TryGetValue(conn.Priority, out var minMax))
                            {
                                sources.Add(new FfiPowerSource(grid.ID, (int)conn.Priority, powered.ComponentId, minMax));
                            }
                        }
                    }
                }
            }

            var gridResults = new FfiGridResult[grids.Count];

            // 2. Pin memory and call Rust
            GCHandle gridsHandle = GCHandle.Alloc(grids.ToArray(), GCHandleType.Pinned);
            GCHandle sourcesHandle = GCHandle.Alloc(sources.ToArray(), GCHandleType.Pinned);
            GCHandle resultsHandle = GCHandle.Alloc(gridResults, GCHandleType.Pinned);

            try
            {
                update_power_grids_rust(
                    gridsHandle.AddrOfPinnedObject(), grids.Count,
                    sourcesHandle.AddrOfPinnedObject(), sources.Count,
                    GetPowerOutput, // Pass the delegate
                    resultsHandle.AddrOfPinnedObject());
            }
            finally
            {
                gridsHandle.Free();
                sourcesHandle.Free();
                resultsHandle.Free();
            }

            // 3. Apply results back to C# objects
            foreach (var result in gridResults)
            {
                if (Powered.Grids.TryGetValue(result.Id, out var grid))
                {
                    grid.Power = result.Power;
                    grid.Voltage = result.Voltage;

                    foreach (Connection c in grid.Connections)
                    {
                        foreach (var device in c.Item.GetComponents<Powered>())
                        {
                            device?.GridResolved(c);
                        }
                    }
                }
            }
        }
    }
}
