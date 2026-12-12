using System.Runtime.InteropServices;
using ExplorerPlus.App.Services;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Tests;

public class EfficiencyModeTests
{
    [Fact]
    public void Efficiency_waits_for_running_operations_and_ends_before_a_window()
    {
        var busy = new BusyOperations();
        var applied = new List<bool>();
        var mode = new EfficiencyMode(() => busy.Count > 0, applied.Add);
        busy.Changed += mode.BusyChanged;

        var copy = busy.Enter("Copying", BusyOperation.Copy);
        mode.Enter();
        Assert.False(mode.IsOn);
        copy.Dispose();
        Assert.True(mode.IsOn);

        var delete = busy.Enter("Deleting", BusyOperation.Delete);
        Assert.False(mode.IsOn);
        delete.Dispose();
        Assert.True(mode.IsOn);

        mode.Leave();
        Assert.False(mode.IsOn);
        busy.Enter("Moving", BusyOperation.Move).Dispose();
        Assert.False(mode.IsOn);
        mode.Leave();

        Assert.Equal([true, false, true, false], applied);
    }

    [Fact]
    public void EcoQoS_and_memory_priority_are_set_and_undone_on_the_process()
    {
        try
        {
            Assert.True(Kernel32.SetEfficiency(Kernel32.CurrentProcess, true));
            var (power, memory) = Read();
            Assert.Equal(Kernel32.PROCESS_POWER_THROTTLING_EXECUTION_SPEED, power.ControlMask);
            Assert.Equal(Kernel32.PROCESS_POWER_THROTTLING_EXECUTION_SPEED, power.StateMask);
            Assert.Equal(Kernel32.MEMORY_PRIORITY_VERY_LOW, memory.MemoryPriority);
        }
        finally
        {
            Assert.True(Kernel32.SetEfficiency(Kernel32.CurrentProcess, false));
        }
        var (after, normal) = Read();
        Assert.Equal(Kernel32.PROCESS_POWER_THROTTLING_EXECUTION_SPEED, after.ControlMask);
        Assert.Equal(0u, after.StateMask);
        Assert.Equal(Kernel32.MEMORY_PRIORITY_NORMAL, normal.MemoryPriority);
    }

    private static (PROCESS_POWER_THROTTLING_STATE, MEMORY_PRIORITY_INFORMATION) Read()
    {
        var power = new PROCESS_POWER_THROTTLING_STATE { Version = Kernel32.PROCESS_POWER_THROTTLING_CURRENT_VERSION };
        var memory = new MEMORY_PRIORITY_INFORMATION();
        Assert.True(Kernel32.GetProcessInformation(Kernel32.CurrentProcess, Kernel32.ProcessPowerThrottling, ref power, Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>()));
        Assert.True(Kernel32.GetProcessInformation(Kernel32.CurrentProcess, Kernel32.ProcessMemoryPriority, ref memory, Marshal.SizeOf<MEMORY_PRIORITY_INFORMATION>()));
        return (power, memory);
    }
}
