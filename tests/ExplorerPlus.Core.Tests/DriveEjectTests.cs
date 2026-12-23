using ExplorerPlus.Core.Shell;
using ExplorerPlus.Indexing;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Tests;

public class DriveEjectTests
{
    private static readonly string SystemRoot = Path.GetPathRoot(Environment.SystemDirectory)!;

    [Fact]
    public void The_system_drive_is_found_among_the_disk_devices()
    {
        var number = DriveEject.DiskNumber(SystemRoot);
        Assert.NotNull(number);
        var disk = Assert.Single(DriveEject.Disks(), d => d.Number == number);
        Assert.NotEqual(0u, disk.Node);
        Assert.NotEqual(0u, disk.Parent);
        Assert.NotEqual(disk.Node, disk.Parent);
    }

    [Fact]
    public void The_system_drive_and_the_page_file_are_never_ejected()
    {
        Assert.Contains(SystemRoot, DriveEject.NeededRoots());
        Assert.False(DriveEject.CanEject(SystemRoot));
        Assert.Null(DriveEject.RootsWith(SystemRoot));
        Assert.Equal(EjectStatus.NotEjectable, DriveEject.Eject(SystemRoot).Status);
    }

    [Theory]
    [InlineData(@"\\server\share")]
    [InlineData(@"C:\Windows")]
    [InlineData("")]
    public void Only_a_drive_root_can_be_ejected(string path) => Assert.False(DriveEject.CanEject(path));

    [Fact]
    public void Slots_of_one_card_reader_are_left_alone()
    {
        DriveEject.Disk[] disks = [new(1, 10, 100), new(2, 20, 200), new(3, 30, 200)];
        Assert.Equal(10u, DriveEject.Pick(disks, 1)!.Node);
        Assert.Null(DriveEject.Pick(disks, 2));
        Assert.Null(DriveEject.Pick(disks, 9));
    }

    [Theory]
    [InlineData(PNP_VETO_TYPE.WindowsApp, @"C:\Windows\notepad.exe", "notepad.exe")]
    [InlineData(PNP_VETO_TYPE.WindowsService, "ExplorerPlusIndex", "Explorer+ Index")]
    [InlineData(PNP_VETO_TYPE.WindowsService, "", null)]
    [InlineData(PNP_VETO_TYPE.OutstandingOpen, @"STORAGE\Volume\{1}", null)]
    [InlineData(PNP_VETO_TYPE.Device, @"USB\VID_0781", null)]
    public void A_veto_names_only_apps_and_services(PNP_VETO_TYPE type, string name, string? expected) =>
        Assert.Equal(expected, DriveEject.NameOf(type, name));

    [Fact]
    public void A_released_volume_stays_out_of_the_index_for_a_while()
    {
        using var host = new IndexHost();
        host.RefreshVolumes();
        var reader = host.Readers.First(r => r.Root.Equals(SystemRoot, StringComparison.OrdinalIgnoreCase));
        host.Release(reader.VolumeName);
        host.RefreshVolumes();
        Assert.DoesNotContain(host.Readers, r => r.VolumeName == reader.VolumeName);
    }
}
