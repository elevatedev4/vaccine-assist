using System.IO;
using VaccineAssist.Desktop.BarcodeCheck;
using Xunit;

namespace VaccineAssist.Desktop.Tests;

/// <summary>"Looking for a particular bag?" (HQ MSG#1855, round 2
/// MSG#2125). Synthetic numbers only.</summary>
public class BarcodeLookingForTests
{
    private const string NotListedNote = "This is a bag you're looking for, but it isn't on the list";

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

    // ---- criterion 2: in the list AND looking for = THIS BAG ----

    [Fact]
    public async Task ReadyBagBeingLookedForShowsThisBagWithUniqueSoundAndPriorityOverFound()
    {
        var sounds = new FakeSounds();
        var vm = new BarcodeCheckViewModel(sounds);
        await LoadListAsync(vm, "1000000001\n1000000002\n");
        vm.LookingForText = "1000000002";

        Assert.Equal(BarcodeScanOutcome.LookingFor, vm.Scan("1000000002"));
        Assert.Equal("THIS BAG", vm.ResultTitle);
        Assert.Equal("The bag you're looking for", vm.ResultNote);
        Assert.True(vm.HasResultNote);
        Assert.Equal("1000000002", vm.LastScanned);
        Assert.Equal(new[] { "lookingfor" }, sounds.Played); // not "found"
    }

    [Fact]
    public async Task LookingForMatchUsesLeadingZeroNormalisation()
    {
        var sounds = new FakeSounds();
        var vm = new BarcodeCheckViewModel(sounds);
        await LoadListAsync(vm, "0007654\n1000000001\n");
        vm.LookingForText = "7654";

        Assert.Equal(BarcodeScanOutcome.LookingFor, vm.Scan("00007654"));
        Assert.Equal(new[] { "lookingfor" }, sounds.Played);
    }

    // ---- criterion 3: looking for, but not in the file ----

    [Fact]
    public async Task LookedForBagNotInTheFileIsNotFoundWithExtraLineAndNormalBuzz()
    {
        var sounds = new FakeSounds();
        var vm = new BarcodeCheckViewModel(sounds);
        await LoadListAsync(vm, "1000000001\n");
        vm.LookingForText = "2000000009";

        Assert.Equal(BarcodeScanOutcome.NotFound, vm.Scan("2000000009"));
        Assert.Equal("NOT FOUND", vm.ResultTitle);
        Assert.Equal(NotListedNote, vm.ResultNote);
        Assert.True(vm.HasResultNote);
        Assert.Equal(new[] { "notfound" }, sounds.Played); // the buzz, not the unique sound
    }

    [Fact]
    public async Task NotListedNoteIsGoneOnTheNextOrdinaryScan()
    {
        var vm = new BarcodeCheckViewModel(new FakeSounds());
        await LoadListAsync(vm, "1000000001\n");
        vm.LookingForText = "2000000009";
        vm.Scan("2000000009");

        Assert.Equal(BarcodeScanOutcome.NotFound, vm.Scan("2000000010"));
        Assert.Equal("", vm.ResultNote);
        Assert.False(vm.HasResultNote);
    }

    [Fact]
    public async Task ResultNoteChangeIsAnnouncedWhenOutcomeStaysNotFound()
    {
        var vm = new BarcodeCheckViewModel(new FakeSounds());
        await LoadListAsync(vm, "1000000001\n");
        vm.LookingForText = "2000000009";
        vm.Scan("2000000010"); // NOT FOUND, no note

        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        vm.Scan("2000000009"); // NOT FOUND, with note

        Assert.Contains("ResultNote", raised);
    }

    // ---- criterion 4: everything else exactly as stable ----

    [Fact]
    public async Task OtherScansAreOrdinaryFoundAndNotFound()
    {
        var sounds = new FakeSounds();
        var vm = new BarcodeCheckViewModel(sounds);
        await LoadListAsync(vm, "1000000001\n1000000002\n");
        vm.LookingForText = "1000000002";

        Assert.Equal(BarcodeScanOutcome.Found, vm.Scan("1000000001"));
        Assert.Equal("FOUND", vm.ResultTitle);
        Assert.Equal("", vm.ResultNote);
        Assert.Equal(new[] { "found" }, sounds.Played);

        sounds.Played.Clear();
        Assert.Equal(BarcodeScanOutcome.NotFound, vm.Scan("3000000003"));
        Assert.Equal("NOT FOUND", vm.ResultTitle);
        Assert.Equal("", vm.ResultNote);
        Assert.Equal(new[] { "notfound" }, sounds.Played);
    }

    [Fact]
    public async Task WithNothingToLookForBehavesLikeStable()
    {
        var sounds = new FakeSounds();
        var vm = new BarcodeCheckViewModel(sounds);
        await LoadListAsync(vm, "1000000001\n");

        Assert.Equal(BarcodeScanOutcome.Found, vm.Scan("1000000001"));
        Assert.Equal(BarcodeScanOutcome.NotFound, vm.Scan("1000000002"));
        Assert.Equal(new[] { "found", "notfound" }, sounds.Played);
    }

    [Fact]
    public void WithoutAFileScansDoNothingEvenForLookedForBarcodes()
    {
        var sounds = new FakeSounds();
        var vm = new BarcodeCheckViewModel(sounds);
        vm.LookingForText = "5550001";

        Assert.False(vm.CanScan);
        Assert.Equal(BarcodeScanOutcome.None, vm.Scan("5550001"));
        Assert.Equal("", vm.ResultTitle);
        Assert.Empty(sounds.Played);
    }

    // ---- criterion 5: in memory only, edits take effect, cleared on close ----

    [Fact]
    public async Task EditingTheFieldTakesEffectImmediately()
    {
        var sounds = new FakeSounds();
        var vm = new BarcodeCheckViewModel(sounds);
        await LoadListAsync(vm, "111\n222\n");

        vm.LookingForText = "111";
        Assert.Equal(BarcodeScanOutcome.LookingFor, vm.Scan("111"));

        vm.LookingForText = "222";
        Assert.Equal(BarcodeScanOutcome.Found, vm.Scan("111"));
        Assert.Equal(BarcodeScanOutcome.LookingFor, vm.Scan("222"));

        vm.LookingForText = "";
        Assert.Equal(BarcodeScanOutcome.Found, vm.Scan("222"));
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
        Assert.Equal("", vm.ResultNote);
        sounds.Played.Clear();
        Assert.Equal(BarcodeScanOutcome.None, vm.Scan("2000000009"));
        Assert.Empty(sounds.Played);
    }

    [Fact]
    public async Task ClearThenReloadDoesNotRememberTheLookingForBarcodes()
    {
        var vm = new BarcodeCheckViewModel(new FakeSounds());
        await LoadListAsync(vm, "1000000001\n");
        vm.LookingForText = "1000000001";
        vm.Clear();

        await LoadListAsync(vm, "1000000001\n");

        Assert.Equal(BarcodeScanOutcome.Found, vm.Scan("1000000001"));
    }

    [Fact]
    public async Task LoadingAFileKeepsTheLookingForBarcodes()
    {
        var vm = new BarcodeCheckViewModel(new FakeSounds());
        vm.LookingForText = "1000000001";

        await LoadListAsync(vm, "1000000001\n");

        Assert.Equal("1000000001", vm.LookingForText);
        Assert.Equal(BarcodeScanOutcome.LookingFor, vm.Scan("1000000001"));
    }

    [Fact]
    public async Task SoundFailureIsSilent()
    {
        var vm = new BarcodeCheckViewModel(new ThrowingSounds());
        await LoadListAsync(vm, "111\n");
        vm.LookingForText = "111";

        Assert.Equal(BarcodeScanOutcome.LookingFor, vm.Scan("111"));
    }

    // ---- the unique sound itself ----

    private static (byte[] Wav, int Rate, short[] Samples) Decode(byte[] wav)
    {
        var rate = BitConverter.ToInt32(wav, 24);
        var samples = new short[(wav.Length - 44) / 2];
        Buffer.BlockCopy(wav, 44, samples, 0, samples.Length * 2);
        return (wav, rate, samples);
    }

    [Fact]
    public void LookingForSoundIsAboutOnePointTwoSecondsAndDiffersFromTheOthers()
    {
        var lookingFor = BarcodeToneWav.BuildLookingFor();

        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(lookingFor, 0, 4));
        Assert.Equal(lookingFor.Length - 44, BitConverter.ToInt32(lookingFor, 40));

        var (_, rate, samples) = Decode(lookingFor);
        var seconds = samples.Length / (double)rate;
        Assert.InRange(seconds, 1.0, 1.4);

        Assert.NotEqual(BarcodeToneWav.BuildError(), lookingFor);
        Assert.NotEqual(BarcodeToneWav.BuildHappy(), lookingFor);
    }

    [Fact]
    public void LookingForSoundIsTwoRisingThreeNoteArpeggios()
    {
        var (_, rate, samples) = Decode(BarcodeToneWav.BuildLookingFor());

        // Estimate the pitch in each 0.19 s note (six notes, a 0.06 s gap
        // after the third) by counting upward zero crossings in the
        // middle of the note.
        double Pitch(double startSeconds)
        {
            var from = (int)((startSeconds + 0.04) * rate);
            var to = (int)((startSeconds + 0.15) * rate);
            var crossings = 0;
            for (var i = from + 1; i < to; i++)
            {
                if (samples[i - 1] < 0 && samples[i] >= 0)
                {
                    crossings++;
                }
            }

            return crossings / ((to - from) / (double)rate);
        }

        const double note = 0.19;
        var firstSet = new[] { Pitch(0), Pitch(note), Pitch(2 * note) };
        var secondStart = 3 * note + 0.06;
        var secondSet = new[] { Pitch(secondStart), Pitch(secondStart + note), Pitch(secondStart + 2 * note) };

        Assert.True(firstSet[0] < firstSet[1] && firstSet[1] < firstSet[2]);
        Assert.True(secondSet[0] < secondSet[1] && secondSet[1] < secondSet[2]);
        Assert.InRange(firstSet[0], 1000, 1100);   // C6
        Assert.InRange(firstSet[2], 1500, 1650);   // G6
        Assert.InRange(secondSet[0], 1000, 1100);
        Assert.InRange(secondSet[2], 1500, 1650);
    }

    [Fact]
    public void LookingForSoundIsBrighterAndLongerThanFoundAndNotFound()
    {
        var happy = Decode(BarcodeToneWav.BuildHappy()).Samples.Length;
        var error = Decode(BarcodeToneWav.BuildError()).Samples.Length;
        var lookingFor = Decode(BarcodeToneWav.BuildLookingFor()).Samples.Length;

        Assert.True(lookingFor > 4 * happy);
        Assert.True(lookingFor > 3 * error);
    }
}
