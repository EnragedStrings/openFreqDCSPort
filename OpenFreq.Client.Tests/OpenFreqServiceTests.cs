using OpenFreq.Common;
using OpenFreq.Client.Models;
using OpenFreqClient.Models;
using OpenFreqAudio;
using OpenFreqClient.Services.Interfaces;

namespace OpenFreq.Client.Tests;

/// <summary>
/// Tests for <see cref="OpenFreqClient.Services.OpenFreqService"/>
/// </summary>
public class OpenFreqServiceTests
{
    private const int Freq = 251_000;

    [Fact]
    public async Task Initialize_CreatesAndInitializesPlayback()
    {
        var h = new ServiceHarness();

        await h.InitializeAsync();

        h.Playback.Received(1).Initialize();
        Assert.Equal(IOpenFreqService.OpenFreqStatus.Disconnected, h.Service.Status);
    }

    [Fact]
    public async Task ConnectAsync_BeforeInitialize_Throws()
    {
        var h = new ServiceHarness();

        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Service.ConnectAsync());
    }

    [Fact]
    public async Task ConnectAsync_SetsConnecting_AndCallsClient()
    {
        var h = new ServiceHarness();
        await h.InitializeAsync();

        await h.Service.ConnectAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(IOpenFreqService.OpenFreqStatus.Connecting, h.Service.Status);
        await h.Client.Received(1).ConnectAsync(Arg.Any<TimeSpan?>());
    }

    [Fact]
    public async Task ClientConnectionState_Authenticated_UpdatesStatusAndReRaises()
    {
        var h = new ServiceHarness();
        await h.InitializeAsync();

        ConnectionStateChangedEventArgs? seen = null;
        h.Service.ConnectionStateChanged += (_, e) => seen = e;

        h.Client.ConnectionStateChanged +=
            Raise.EventWith(new ConnectionStateChangedEventArgs(ConnectionState.Authenticated));

        Assert.Equal(IOpenFreqService.OpenFreqStatus.Authenticated, h.Service.Status);
        Assert.NotNull(seen);
        Assert.Equal(ConnectionState.Authenticated, seen!.State);
    }

    [Fact]
    public async Task ClientConnectionState_Disconnected_ClearsTunedSlots()
    {
        var h = new ServiceHarness();
        await h.InitializeAuthenticatedAsync();
        var slot = Guid.NewGuid();
        await h.Service.JoinFrequencyAsync(Freq, slot, ServiceHarness.NewRadioStation());
        Assert.True(h.Service.IsFrequencyJoined(Freq, slot));

        h.Client.ConnectionStateChanged +=
            Raise.EventWith(new ConnectionStateChangedEventArgs(ConnectionState.Disconnected));

        Assert.False(h.Service.IsFrequencyJoined(Freq, slot));
    }

    [Fact]
    public async Task JoinFrequency_Authenticated_TunesPlaybackAndJoinsServer()
    {
        var h = new ServiceHarness();
        await h.InitializeAuthenticatedAsync();
        var slot = Guid.NewGuid();

        await h.Service.JoinFrequencyAsync(Freq, slot, ServiceHarness.NewRadioStation());

        h.Playback.Received(1).TuneFrequency(Freq, slot);
        await h.Client.Received(1).JoinFrequencyAsync(Freq);
        Assert.True(h.Service.IsFrequencyJoined(Freq, slot));
    }

    [Fact]
    public async Task ChangingFrequency_KeepsTheSlotsVolumeAndPan()
    {
        var h = new ServiceHarness();
        await h.InitializeAuthenticatedAsync();
        var slot = Guid.NewGuid();
        const int newFreq = Freq + 1000;

        await h.Service.JoinFrequencyAsync(Freq, slot, ServiceHarness.NewRadioStation());
        h.Service.SetVolume(Freq, slot, 0.3f);
        h.Service.SetPan(Freq, slot, -50);
        await h.Service.LeaveFrequencyAsync(Freq, slot);
        await h.Service.JoinFrequencyAsync(newFreq, slot, ServiceHarness.NewRadioStation());

        h.Playback.Received(1).SetFrequencyVolume(newFreq, slot, 0.3f);
        h.Playback.Received(1).SetFrequencyPan(newFreq, slot, -50);
    }

    [Fact]
    public async Task JoiningWithNoVolumeSet_LeavesPlaybackDefaults()
    {
        var h = new ServiceHarness();
        await h.InitializeAuthenticatedAsync();
        var slot = Guid.NewGuid();

        await h.Service.JoinFrequencyAsync(Freq, slot, ServiceHarness.NewRadioStation());

        h.Playback.DidNotReceive().SetFrequencyVolume(Arg.Any<int>(), Arg.Any<Guid>(), Arg.Any<float>());
        h.Playback.DidNotReceive().SetFrequencyPan(Arg.Any<int>(), Arg.Any<Guid>(), Arg.Any<int>());
    }

    [Fact]
    public async Task JoinFrequency_NotAuthenticated_IsNoOp()
    {
        var h = new ServiceHarness();
        await h.InitializeAsync(); // not authenticated
        var slot = Guid.NewGuid();

        await h.Service.JoinFrequencyAsync(Freq, slot, ServiceHarness.NewRadioStation());

        Assert.False(h.Service.IsFrequencyJoined(Freq, slot));
        await h.Client.DidNotReceive().JoinFrequencyAsync(Arg.Any<int>());
        h.Playback.DidNotReceive().TuneFrequency(Arg.Any<int>(), Arg.Any<Guid>());
    }

    [Fact]
    public async Task LeaveFrequency_LastSlot_UntunesAndLeavesServer()
    {
        var h = new ServiceHarness();
        await h.InitializeAuthenticatedAsync();
        var slot = Guid.NewGuid();
        await h.Service.JoinFrequencyAsync(Freq, slot, ServiceHarness.NewRadioStation());

        await h.Service.LeaveFrequencyAsync(Freq, slot);

        h.Playback.Received(1).UntuneFrequency(Freq, slot);
        await h.Client.Received(1).LeaveFrequencyAsync(Freq);
        Assert.False(h.Service.IsFrequencyJoined(Freq, slot));
    }

    [Fact]
    public async Task ClientFrequencyJoined_ReRaisesEvent()
    {
        var h = new ServiceHarness();
        await h.InitializeAsync();

        FrequencyJoinedEventArgs? seen = null;
        h.Service.FrequencyJoined += (_, e) => seen = e;

        h.Client.FrequencyJoined +=
            Raise.EventWith(new FrequencyJoinedEventArgs(Freq, new List<ChannelStateMessage.Peer>()));

        Assert.NotNull(seen);
        Assert.Equal(Freq, seen!.FrequencyKhz);
    }

    [Fact]
    public async Task ClientPeerJoined_StartsPushStreamAndReRaises()
    {
        var h = new ServiceHarness();
        await h.InitializeAsync();

        PeerEventArgs? seen = null;
        h.Service.PeerJoined += (_, e) => seen = e;

        h.Client.PeerJoined += Raise.EventWith(new PeerEventArgs("peer1", "Bob", Freq));

        Assert.NotNull(seen);
        Assert.Equal("peer1", seen!.PeerId);
        h.Playback.Received(1).StartPushStream(
            Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<OpenFreqAudio.AudioParams>());
    }

    [Fact]
    public async Task ClientPeerLeft_ReRaises()
    {
        var h = new ServiceHarness();
        await h.InitializeAsync();

        PeerEventArgs? seen = null;
        h.Service.PeerLeft += (_, e) => seen = e;

        h.Client.PeerLeft += Raise.EventWith(new PeerEventArgs("peer1", "Bob", Freq));

        Assert.NotNull(seen);
        Assert.Equal("peer1", seen!.PeerId);
    }

    [Fact]
    public async Task ClientAllPeersStatus_ReRaises()
    {
        var h = new ServiceHarness();
        await h.InitializeAsync();

        AllPeersStatusEventArgs? seen = null;
        h.Service.AllPeersStatusChanged += (_, e) => seen = e;

        h.Client.AllPeersStatusUpdateReceived +=
            Raise.EventWith(new AllPeersStatusEventArgs(new SortedDictionary<int, List<PeerData>>()));

        Assert.NotNull(seen);
    }

    [Fact]
    public async Task Setters_ForwardToPlayback()
    {
        var h = new ServiceHarness();
        await h.InitializeAsync();
        var slot = Guid.NewGuid();

        h.Service.SetVolume(Freq, slot, 0.5f);
        h.Service.SetPan(Freq, slot, 25);
        h.Service.SetSquelch(Freq, slot, isSquelchClosed: true);

        h.Playback.Received(1).SetFrequencyVolume(Freq, slot, 0.5f);
        h.Playback.Received(1).SetFrequencyPan(Freq, slot, 25);
        h.Playback.Received(1).SetSquelchLevel(Freq, slot, 1f);
    }

    [Fact]
    public async Task StartRecording_DeviceSink_StartsMonitorAndRaisesEvent()
    {
        var h = new ServiceHarness();
        await h.InitializeAsync();
        h.Service.Sink = IOpenFreqService.CaptureSink.Device;
        h.Service.MonitorDeviceIndex = 3;
        h.Playback.IsMonitoring.Returns(true); // monitor "started" successfully

        bool? recordingState = null;
        h.Service.RecordingStateChanged += (_, on) => recordingState = on;

        h.Service.StartRecording();

        h.Playback.Received(1).StartMonitor(3);
        Assert.True(recordingState);
    }

    [Fact]
    public async Task StopRecording_WhenCapturing_StopsAndRaisesEvent()
    {
        var h = new ServiceHarness();
        await h.InitializeAsync();
        h.Playback.IsCapturing.Returns(true);

        bool? recordingState = null;
        h.Service.RecordingStateChanged += (_, on) => recordingState = on;

        h.Service.StopRecording();

        h.Playback.Received(1).StopRecording();
        Assert.False(recordingState);
    }

    /// <summary>Regression test for a bug where SATCOM audio was blocked by terrestrial
    /// distance/LOS between the two AIRCRAFT -- the wrong question for a bent-pipe satellite
    /// relay, where a receiver only ever needs its own leg to the satellite (see
    /// docs/SATCOM_SIMULATION.md's "Independent per-leg evaluation"). Two aircraft could both
    /// show a fully "Good" server-computed SATCOM link and still hear nothing from each other,
    /// purely because CalculateAudioParamsSync's terrestrial free-space/LOS model has no idea
    /// SATCOM exists and computed (and enforced) SignalBlocked anyway.</summary>
    [Fact]
    public async Task SatcomActiveFrequency_BypassesTerrestrialSignalBlocked()
    {
        var h = new ServiceHarness();
        await h.InitializeAuthenticatedAsync();
        var slot = Guid.NewGuid();
        await h.Service.JoinFrequencyAsync(Freq, slot, ServiceHarness.NewRadioStation());

        // CalculateAudioParamsSync only ever calls ISignalCalculator when _signalCalculator is
        // non-null, which only happens after LoadHeightmap -- without this, every packet takes
        // the "no terrain data" fallback path (a flat default AudioParams, SignalBlocked=false)
        // regardless of what the mock below is configured to return.
        h.Service.LoadHeightmap("fake.dem");

        // Simulate the terrestrial model deciding this transmitter is unreachable (e.g. the
        // receiver is in a valley relative to them) -- SignalBlocked=true regardless of inputs.
        h.SignalCalculator.CalculateAudioParams(default, default, default, default, default, default,
                default, default, default, default, default, default, default, default)
            .ReturnsForAnyArgs(new AudioParams { RadioFrequencyKHz = Freq, SignalBlocked = true });

        var metadata = new AudioPacketMetadata
        {
            ClientId = "peer1",
            Frequencies = [new FrequencyTransmission(Freq, 10.0, 0.0, new Vector3(50_000, 0, 50_000), null, false)]
        };
        var audioData = new AudioDataEventArgs("peer1", new short[] { 1, 2, 3 }, metadata);

        // Baseline: an ordinary (non-SATCOM) frequency respects the terrestrial block.
        h.Client.AudioDataReceived += Raise.EventWith(audioData);
        h.Playback.DidNotReceive().PushAudioData(Arg.Any<string>(), Arg.Any<Memory<short>>(),
            Arg.Any<AmbientNoiseType>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>());

        // Mark this frequency SATCOM-active (as ChannelCardListViewModel does from the server's
        // live SatcomLinkStateMessage.Available) -- the SAME blocked geometry must no longer gate
        // delivery.
        h.Service.SetSatcomState(Freq, slot, isActive: true, frameErrorRate: 0.0, burstSeverity: 0.0);

        h.Client.AudioDataReceived += Raise.EventWith(audioData);
        h.Playback.Received(1).PushAudioData(Arg.Any<string>(), Arg.Any<Memory<short>>(),
            Arg.Any<AmbientNoiseType>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<bool>());
    }

    // --- GCI "monitor all frequencies" scanner ---

    private static SortedDictionary<int, List<PeerData>> PeersOn(int frequencyKhz, params string[] peerIds) =>
        new() { [frequencyKhz] = peerIds.Select(id => new PeerData(id, id, PeerData.PeerStatus.Receiving)).ToList() };

    [Fact]
    public async Task MonitorAllFrequenciesDisabled_AllPeersStatus_NeverJoinsAsScanner()
    {
        var h = new ServiceHarness();
        await h.InitializeAuthenticatedAsync();

        h.Client.AllPeersStatusUpdateReceived += Raise.EventWith(new AllPeersStatusEventArgs(PeersOn(Freq, "pilot1")));

        await h.Client.DidNotReceive().JoinFrequencyAsync(Freq, isObserver: true);
    }

    [Fact]
    public async Task MonitorAllFrequenciesEnabled_NewActiveFrequency_JoinsAsObserver()
    {
        var h = new ServiceHarness();
        await h.InitializeAuthenticatedAsync();
        h.Service.MonitorAllFrequenciesEnabled = true;

        h.Client.AllPeersStatusUpdateReceived += Raise.EventWith(new AllPeersStatusEventArgs(PeersOn(Freq, "pilot1")));

        await h.Client.Received(1).JoinFrequencyAsync(Freq, isObserver: true);
    }

    [Fact]
    public async Task MonitorAllFrequenciesEnabled_ReportsScannedTransmissions()
    {
        var h = new ServiceHarness();
        await h.InitializeAuthenticatedAsync();
        h.Service.MonitorAllFrequenciesEnabled = true;

        AllPeersStatusEventArgs? seen = null;
        h.Service.ScannedTransmissionsChanged += (_, e) => seen = e;

        h.Client.AllPeersStatusUpdateReceived += Raise.EventWith(new AllPeersStatusEventArgs(PeersOn(Freq, "pilot1")));

        Assert.NotNull(seen);
        Assert.True(seen!.AllPeers.ContainsKey(Freq));
    }

    [Fact]
    public async Task MonitorAllFrequenciesEnabled_FrequencyAlreadyManuallyJoined_NeverScanned()
    {
        var h = new ServiceHarness();
        await h.InitializeAuthenticatedAsync();
        var slot = Guid.NewGuid();
        await h.Service.JoinFrequencyAsync(Freq, slot, ServiceHarness.NewRadioStation());
        h.Client.ClearReceivedCalls();

        h.Service.MonitorAllFrequenciesEnabled = true;
        h.Client.AllPeersStatusUpdateReceived += Raise.EventWith(new AllPeersStatusEventArgs(PeersOn(Freq, "pilot1")));

        await h.Client.DidNotReceive().JoinFrequencyAsync(Freq, isObserver: true);
    }

    [Fact]
    public async Task MonitorAllFrequenciesEnabled_FrequencyGoesQuiet_LeavesScannerSlot()
    {
        var h = new ServiceHarness();
        await h.InitializeAuthenticatedAsync();
        h.Service.MonitorAllFrequenciesEnabled = true;

        h.Client.AllPeersStatusUpdateReceived += Raise.EventWith(new AllPeersStatusEventArgs(PeersOn(Freq, "pilot1")));
        await h.Client.Received(1).JoinFrequencyAsync(Freq, isObserver: true);

        // pilot1 leaves -- the frequency is empty in the next status update.
        h.Client.AllPeersStatusUpdateReceived +=
            Raise.EventWith(new AllPeersStatusEventArgs(new SortedDictionary<int, List<PeerData>>()));

        await h.Client.Received(1).LeaveFrequencyAsync(Freq);
    }

    [Fact]
    public async Task DisablingMonitorAllFrequencies_LeavesAllCurrentlyScannedSlots()
    {
        var h = new ServiceHarness();
        await h.InitializeAuthenticatedAsync();
        h.Service.MonitorAllFrequenciesEnabled = true;

        h.Client.AllPeersStatusUpdateReceived += Raise.EventWith(new AllPeersStatusEventArgs(PeersOn(Freq, "pilot1")));
        await h.Client.Received(1).JoinFrequencyAsync(Freq, isObserver: true);

        h.Service.MonitorAllFrequenciesEnabled = false;

        await h.Client.Received(1).LeaveFrequencyAsync(Freq);
    }

    [Fact]
    public async Task ClientFrequencyJoined_MarksOnlyTunedSlotsConnected()
    {
        var h = new ServiceHarness();
        await h.InitializeAuthenticatedAsync();
        var tuned = Guid.NewGuid();
        await h.Service.JoinFrequencyAsync(Freq, tuned, ServiceHarness.NewRadioStation());

        var connectedSlots = new List<Guid>();
        h.Service.FrequencyConnectionStatusChanged += (_, e) =>
        {
            if (e.ConnectionStatus == Channel.ChannelConnectionStatus.Connected) connectedSlots.Add(e.SlotId);
        };

        h.Client.FrequencyJoined +=
            Raise.EventWith(new FrequencyJoinedEventArgs(Freq, new List<ChannelStateMessage.Peer>()));

        // Cards can sit on this frequency without having joined it; only the slot that tuned may
        // go Connected, or PTT would transmit on a slot the audio path can't resolve (upstream dfd9adc).
        Assert.Equal(tuned, Assert.Single(connectedSlots));
    }

    [Fact]
    public async Task HudTapeHotMic_KeepsMicOpenWithMeterAndNormalizationOff()
    {
        // 2026-11-13: with the input meter and mic normalization off, the mic was closed whenever the radio
        // wasn't keyed, so the HUD tape hot mic never got any audio.
        var h = new ServiceHarness();
        await h.InitializeAsync();
        h.Service.InputMeterEnabled = false;
        h.Service.MicNormalizationEnabled = false;

        h.Playback.WantsHotMic.Returns(false);
        Assert.False(h.Service.WantMicCapture);

        h.Playback.WantsHotMic.Returns(true); // HUD Recorder feed running + hot mic on
        Assert.True(h.Service.WantMicCapture);
    }

    [Fact]
    public async Task HudTapeHotMic_MaskFollowsTheCockpit_NotAnEarlierGroundLocation()
    {
        // 2026-11-24: a saved GCI/AWACS location joined before the DCS cockpit kept the own-voice station until the
        // first key-up, so the hot mic got that location's room filter instead of the (measured) mask.
        var h = new ServiceHarness();
        await h.InitializeAuthenticatedAsync();
        var gci = new RadioStationData
        {
            Type = RadioStationData.RadioStationType.STATIONARY,
            Preset = RadioStationPresets.GCI_LowTower, Ppm = 0,
        };
        var cockpit = new RadioStationData
        {
            Type = RadioStationData.RadioStationType.DCS,
            Preset = RadioStationPresets.FighterF16, Ppm = 0,
        };

        await h.Service.JoinFrequencyAsync(Freq, Guid.NewGuid(), gci);
        await h.Service.JoinFrequencyAsync(Freq + 1000, Guid.NewGuid(), cockpit);

        Assert.Equal(AmbientNoiseType.AirF16, h.Playback.OwnVoiceAmbient);
    }

    [Fact]
    public async Task OwnVoiceStation_MovesOffALocationThatWasLeft()
    {
        var h = new ServiceHarness();
        await h.InitializeAuthenticatedAsync();
        var gci = new RadioStationData
        {
            Type = RadioStationData.RadioStationType.STATIONARY,
            Preset = RadioStationPresets.GCI_LowTower, Ppm = 0,
        };
        var a10 = new RadioStationData
        {
            Type = RadioStationData.RadioStationType.STATIONARY,
            Preset = RadioStationPresets.AttackA10, Ppm = 0,
        };
        var gciSlot = Guid.NewGuid();
        await h.Service.JoinFrequencyAsync(Freq, gciSlot, gci);
        await h.Service.JoinFrequencyAsync(Freq + 1000, Guid.NewGuid(), a10);

        await h.Service.LeaveFrequencyAsync(Freq, gciSlot);

        Assert.Equal(AmbientNoiseType.AirA10, h.Playback.OwnVoiceAmbient);
    }

    [Fact]
    public async Task HudTapeHotMic_GetsTheCockpitMask_WithNothingJoined()
    {
        // 2026-11-24: a user who only started the program (no radio joined, so no own-voice station) got the hot
        // mic with no mask at all. The DCS/BMS location now sets it as soon as it exists.
        var h = new ServiceHarness();
        await h.InitializeAsync(); // not even connected
        var cockpit = new RadioStationData
        {
            Type = RadioStationData.RadioStationType.DCS,
            Preset = RadioStationPresets.AttackA10, Ppm = 0,
        };

        h.Service.SetCockpitStation(cockpit);
        Assert.Equal(AmbientNoiseType.AirA10, h.Playback.OwnVoiceAmbient);

        cockpit.Preset = RadioStationPresets.FighterF16; // aircraft change in DCS
        Assert.Equal(AmbientNoiseType.AirF16, h.Playback.OwnVoiceAmbient);
    }
}
