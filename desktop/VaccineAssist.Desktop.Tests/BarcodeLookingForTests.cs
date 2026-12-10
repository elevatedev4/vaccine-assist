using System.IO;
using VaccineAssist.Desktop.BarcodeCheck;
using Xunit;

namespace VaccineAssist.Desktop.Tests;

/// <summary>"Looking for a particular bag?" (HQ MSG#1855). Synthetic
/// numbers only.</summary>
public class BarcodeLookingForTests
{
    private sealed class FakeSounds : IBarcodeSoundPlayer
    {
        public List<string> Played { get; } = new();
        public void PlayFound() => Played.Add("found");
        public void PlayNotFound() => Played.Add("notfound");
        public void PlayLookingForBag() => Played.Add("lookingfor");
    }

    private sealed class ThrowingSounds : IBarcodeSoundPlayer
    {
        public void PlayFound() => throw new InvalidOperationException();
        public void PlayNotFound() => throw new InvalidOperationException();
        public void PlayLookingForBag() => throw new InvalidOperationException();
    }

    private static async Task LoadListAsync(BarcodeCheckViewModel vm, string csv)
    {
        var path = Path.Combine(Path.GetTempPath(), $"barcode-lf-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, csv);
        try
        {
            await vm.LoadFileAsync(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---- parsing ----

    [Fact]
    public void ParseSplitsOnCommasAndTrims()
    {
        Assert.Equal(new[] { "111", "222", "333" }, BarcodeLookingFor.Parse(" 111 ,222,  333"));
    }

    [Fact]
    public void ParseIgnoresBlanksAndEmptyEntries()
    {
        Assert.Equal(new[] { "111", "222" }, BarcodeLookingFor.Parse(",, 111 , ,\t,222,,"));
        Assert.Empty(BarcodeLookingFor.Parse(""));
        Assert.Empty(BarcodeLookingFor.Parse("   "));
        Assert.Empty(BarcodeLookingFor.Parse(",,,"));
        Assert.Empty(BarcodeLookingFor.Parse(null));
    }

    [Fact]
    public void ParseDropsDuplicatesKeepingFirst()
    {
        Assert.Equal(new[] { "111", "222" }, BarcodeLookingFor.Parse("111,222, 111 ,222"));
    }

    [Fact]
    public void DuplicatesCountOnce()
    {
        var lookingFor = new BarcodeLookingFor();
        lookingFor.Set("111,0111, 111");
        Assert.Equal(1, lookingFor.Count);
    }

    // ---- normalisation parity with the list match ----

    [Theory]
    [InlineData("12345", "12345")]
    [InlineData("0012345", "12345")]
    [InlineData("12345", "000012345")]
    [InlineData("000", "0")]
    [InlineData("  12345  ", "12345")]
    [InlineData("12345", "12345\t")]
    [InlineData("12345", "12 345")]
    [InlineData("12345", "12345a")]
    [InlineData("abc", "abc")]
    [InlineData("1.5E+3", "1.5E+3")]
    public void MatchesExactlyWhenTheListMatcherWould(string entry, string scanned)
    {
        var matcher = new BarcodeMatcher();
        matcher.Load(new[] { entry });
        var lookingFor = new BarcodeLookingFor();
        lookingFor.Set(entry);

        Assert.Equal(matcher.Contains(scanned), lookingFor.Contains(scanned));
    }

    [Fact]
    public void LeadingZerosAndSpacesAreIgnoredOnBothSides()
    {
        var lookingFor = new BarcodeLookingFor();
        lookingFor.Set(" 0012345 , 678 ");

        Assert.True(lookingFor.Contains("12345"));
        Assert.True(lookingFor.Contains(" 00678 "));
        Assert.False(lookingFor.Contains("123456"));
        Assert.False(lookingFor.Contains(""));
        Assert.False(lookingFor.Contains(null));
    }

    // ---- match priority + sound sequence selection (view model) ----

    [Fact]
    public void LookingForMatchWorksWithNoListLoaded()
    {
        var sounds = new FakeSounds();
        var vm = new BarcodeCheckViewModel(sounds);
        Assert.False(vm.CanScan);

        vm.LookingForText = "5550001, 5550002";

        Assert.False(vm.HasList);
        Assert.True(vm.CanScan);
        Assert.Equal(BarcodeScanOutcome.LookingFor, vm.Scan("5550002"));
        Assert.Equal("Found the bag you're looking for", vm.ResultTitle);
        Assert.Equal("5550002", vm.LastScanned);
        Assert.Equal(new[] { "lookingfor" }, sounds.Played);
    }

    [Fact]
    public void NonMatchWithNoListDoesNothingAndClearsStaleHighlight()
    {
        var sounds = new FakeSounds();
        var vm = new BarcodeCheckViewModel(sounds);
        vm.LookingForText = "5550001";
        vm.Scan("5550001");
        sounds.Played.Clear();

        Assert.Equal(BarcodeScanOutcome.None, vm.Scan("9990000"));
        Assert.Equal(BarcodeScanOutcome.None, vm.LastOutcome);
        Assert.Equal("", vm.ResultTitle);
        Assert.Empty(sounds.Played);
    }

    [Fact]
    public async Task LookingForTakesPriorityOverFoundInTheList()
    {
        var sounds = new FakeSounds();
        var vm = new BarcodeCheckViewModel(sounds);
        await LoadListAsync(vm, "1000000001\n1000000002\n");
        vm.LookingForText = "1000000002";

        Assert.Equal(BarcodeScanOutcome.LookingFor, vm.Scan("1000000002"));
        Assert.Equal(new[] { "lookingfor" }, sounds.Played); // not "found"

        sounds.Played.Clear();
        Assert.Equal(BarcodeScanOutcome.Found, vm.Scan("1000000001"));
        Assert.Equal(new[] { "found" }, sounds.Played);
    }

    [Fact]
    public async Task LookingForTakesPriorityOverNotFoundInTheList()
    {
        var sounds = new FakeSounds();
        var vm = new BarcodeCheckViewModel(sounds);
        await LoadListAsync(vm, "1000000001\n");
        vm.LookingForText = "2000000009";

        Assert.Equal(BarcodeScanOutcome.LookingFor, vm.Scan("2000000009"));
        Assert.Equal(new[] { "lookingfor" }, sounds.Played); // not "notfound"

        sounds.Played.Clear();
        Assert.Equal(BarcodeScanOutcome.NotFound, vm.Scan("2000000010"));
        Assert.Equal(new[] { "notfound" }, sounds.Played);
    }

    [Fact]
    public async Task LookingForMatchUsesLeadingZeroNormalisation()
    {
        var sounds = new FakeSounds();
        var vm = new BarcodeCheckViewModel(sounds);
        await LoadListAsync(vm, "1000000001\n");
        vm.LookingForText = "0007654";

        Assert.Equal(BarcodeScanOutcome.LookingFor, vm.Scan("7654"));
    }

    [Fact]
    public void EditingTheFieldTakesEffectImmediately()
    {
        var sounds = new FakeSounds();
        var vm = new BarcodeCheckViewModel(sounds);

        vm.LookingForText = "111";
        Assert.Equal(BarcodeScanOutcome.LookingFor, vm.Scan("111"));

        vm.LookingForText = "222";
        Assert.Equal(BarcodeScanOutcome.None, vm.Scan("111"));
        Assert.Equal(BarcodeScanOutcome.LookingFor, vm.Scan("222"));

        vm.LookingForText = "";
        Assert.False(vm.CanScan);
        Assert.Equal(BarcodeScanOutcome.None, vm.Scan("222"));
    }

    [Fact]
    public void CanScanChangeIsAnnounced()
    {
        var vm = new BarcodeCheckViewModel(new FakeSounds());
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.LookingForText = "111";

        Assert.Contains("CanScan", raised);
    }

    [Fact]
    public async Task ClearWipesTheLookingForBarcodesToo()
    {
        var sounds = new FakeSounds();
        var vm = new BarcodeCheckViewModel(sounds);
        await LoadListAsync(vm, "1000000001\n");
        vm.LookingForText = "2000000009";
        vm.Scan("2000000009");

        vm.Clear();

        Assert.Equal("", vm.LookingForText);
        Assert.False(vm.CanScan);
        Assert.Equal(BarcodeScanOutcome.None, vm.LastOutcome);
        sounds.Played.Clear();
        Assert.Equal(BarcodeScanOutcome.None, vm.Scan("2000000009"));
        Assert.Empty(sounds.Played);
    }

    [Fact]
    public async Task LoadingAFileKeepsTheLookingForBarcodes()
    {
        var vm = new BarcodeCheckViewModel(new FakeSounds());
        vm.LookingForText = "2000000009";

        await LoadListAsync(vm, "1000000001\n");

        Assert.Equal("2000000009", vm.LookingForText);
        Assert.Equal(BarcodeScanOutcome.LookingFor, vm.Scan("2000000009"));
    }

    [Fact]
    public void SoundFailureIsSilent()
    {
        var vm = new BarcodeCheckViewModel(new ThrowingSounds());
        vm.LookingForText = "111";

        Assert.Equal(BarcodeScanOutcome.LookingFor, vm.Scan("111"));
    }

    // ---- the sound itself ----

    [Fact]
    public void LookingForSoundIsTwoToThreePlusTimesTheNotFoundSound()
    {
        var error = BarcodeToneWav.BuildError();
        var lookingFor = BarcodeToneWav.BuildLookingFor();

        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(lookingFor, 0, 4));
        Assert.Equal(lookingFor.Length - 44, BitConverter.ToInt32(lookingFor, 40));

        var ratio = (lookingFor.Length - 44) / (double)(error.Length - 44);
        Assert.InRange(ratio, 2.5, 3.6);
        Assert.NotEqual(error, lookingFor);
    }
}
