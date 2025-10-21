
use rayon::prelude::*;
use std::collections::HashMap;
use std::slice;

// ---------------- FFI Data Structures ----------------

#[repr(C)]
#[derive(Clone, Copy)]
pub struct FfiPowerRange {
    pub min: f32,
    pub max: f32,
    pub reactor_max_output: f32,
}

#[repr(C)]
pub struct FfiGridInput {
    pub id: i32,
    pub load: f32,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct FfiPowerSource {
    pub grid_id: i32,
    pub priority: i32,
    pub component_id: u64,
    pub min_max_power: FfiPowerRange,
}

#[repr(C)]
#[derive(Default)]
pub struct FfiGridResult {
    pub id: i32,
    pub power: f32,
    pub voltage: f32,
}

// The C# delegate for the callback function
type GetPowerOutputCallback = extern "C" fn(
    component_id: u64,
    grid_power: f32,
    grid_load: f32,
    min_max_power: FfiPowerRange,
) -> f32;


// ---------------- Core Logic ----------------

/// Main function to be called from C#.
/// This function is thread-safe and performs calculations in parallel.
#[unsafe(no_mangle)]
pub extern "C" fn update_power_grids_rust(
    grids_ptr: *const FfiGridInput,
    grid_count: usize,
    sources_ptr: *const FfiPowerSource,
    source_count: usize,
    get_power_output_callback: GetPowerOutputCallback,
    results_ptr: *mut FfiGridResult,
) {
    // Unsafe block to convert raw pointers from C# into safe Rust slices
    let grids: &[FfiGridInput] = unsafe { slice::from_raw_parts(grids_ptr, grid_count) };
    let sources: &[FfiPowerSource] = unsafe { slice::from_raw_parts(sources_ptr, source_count) };
    let results: &mut [FfiGridResult] = unsafe { slice::from_raw_parts_mut(results_ptr, grid_count) };

    // 1. Group power sources by their grid_id for quick lookup.
    let sources_by_grid: HashMap<i32, Vec<FfiPowerSource>> =
        sources.iter().fold(HashMap::new(), |mut acc, src| {
            acc.entry(src.grid_id).or_default().push(*src);
            acc
        });

    // 2. Process grids in parallel using Rayon.
    grids
        .par_iter()
        .zip(results.par_iter_mut())
        .for_each(|(grid, result)| {
            let mut grid_power = 0.0;
            let grid_load = grid.load;

            if let Some(grid_sources) = sources_by_grid.get(&grid.id) {
                // Group sources by priority
                let mut sources_by_priority: HashMap<i32, Vec<FfiPowerSource>> = HashMap::new();
                for src in grid_sources {
                    sources_by_priority.entry(src.priority).or_default().push(*src);
                }

                let mut sorted_priorities: Vec<_> = sources_by_priority.keys().collect();
                sorted_priorities.sort();

                // 3. Iterate through priorities in order (e.g., Reactors first)
                for priority in sorted_priorities {
                    if let Some(priority_sources) = sources_by_priority.get(priority) {

                        // Assume all sources in a priority group share the same MinMaxPower range,
                        // as per the original C# logic. We just need one.
                        if let Some(first_source) = priority_sources.first() {
                            let group_min_max_power = first_source.min_max_power;
                            let mut added_power_in_group = 0.0;

                            // 4. Get final power output from each source via C# callback
                            for source in priority_sources {
                                added_power_in_group += get_power_output_callback(
                                    source.component_id,
                                    grid_power,
                                    grid_load,
                                    group_min_max_power,
                                );
                            }
                            grid_power += added_power_in_group;
                        }
                    }
                }
            }

            // 5. Calculate final voltage for the grid
            let voltage = if grid_load > 1E-10 {
                (grid_power / grid_load).min(1000.0)
            } else {
                1.0
            };
            
            // 6. Store results
            *result = FfiGridResult {
                id: grid.id,
                power: grid_power,
                voltage: if voltage.is_sign_negative() { 0.0 } else { voltage },
            };
        });
}
