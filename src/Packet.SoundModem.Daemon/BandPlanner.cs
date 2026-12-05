using Packet.SoundModem.Modems;

namespace Packet.SoundModem.Daemon;

/// <summary>
/// Turns a configuration written in RF terms into the dial the operator has to set and the
/// audio centre each modem then needs.
/// </summary>
/// <remarks>
/// Bandwidths come from the modems themselves via <see cref="ModemBandProbe"/> rather than a
/// table, so the plan is checked against what the modes actually occupy. ARDOP is the one
/// exception - it has no fixed width to measure, its bandwidth being negotiated per session -
/// so it plans for the configured cap, or the widest it can reach.
/// </remarks>
internal static class BandPlanner
{
    /// <summary>ARDOP's widest negotiable session, and so what it must be planned for by default.</summary>
    private const double ArdopWidestHz = ArdopChannelBridge.WidestBandwidthHz;

    /// <summary>
    /// Plans <paramref name="modems"/>, mutating each entry's <see cref="ModemConfig.Frequency"/>
    /// to the audio centre the plan calls for. Returns null when no modem is RF-addressed, which
    /// leaves the audio-centre configuration alone.
    /// </summary>
    /// <param name="passbandCeilingHz">
    /// How far up the audio band this station's radio can be opened. The nominal SSB figure for a
    /// rig the daemon cannot touch; <see cref="Passband.WideCeilingHz"/> for one whose transmit and
    /// receive filters it sets itself, which is what lets a 3 kHz waveform be planned at all.
    /// </param>
    internal static RfPlan.Result? Plan(
        IReadOnlyList<ModemConfig> modems, string sideband, double? pinnedDialHz, int dspRate,
        double? passbandCeilingHz = null)
    {
        // Modems that transmit only under a tuned lease (issue #760) are planned alone, by
        // PlanLeaseOnly; the everyday dial and passband are for the others.
        if (modems.Any(m => m.TransmitOnlyUnderLease))
        {
            modems = [.. modems.Where(m => !m.TransmitOnlyUnderLease)];
        }

        if (!modems.Any(m => m.RfFrequency is not null))
        {
            return null;
        }

        // A channel radio takes a different route through all of this, and takes it first. On FM
        // "rfFrequency" states the channel the modem is on rather than a place in a passband, so
        // there is no dial to choose, nothing to move, and no audio centre to write back - which
        // is also why the baseband refusal below does not apply: c4fsk on an FM set is the
        // ordinary case, and "put it on 145.3" means exactly what it says there.
        if (RfPlan.IsFmRadio(sideband))
        {
            return RfPlan.Solve(
                [.. modems.Select(m => new RfSlot(
                    m.SubChannel, m.Mode, m.RfFrequency!.Value, WidthOf(m, dspRate),
                    FixedCentreHz: m.Frequency ?? ModemCatalog.DefaultCentreFrequencyFor(m.Mode)))],
                sideband,
                pinnedDialHz);
        }

        // A mode with no audio centre at all cannot be placed on the band by one: fsk9600 and the
        // c4fsk family are baseband, occupying DC upwards, so "put it at 7.0516 MHz" has no meaning
        // for them. Said plainly here rather than left to produce a plan that cannot be built.
        ModemConfig? baseband = modems.FirstOrDefault(
            m => !DaemonConfig.IsArdop(m.Mode)
                 && !ModemCatalog.AcceptsCentreFrequency(m.Mode)
                 && ModemCatalog.DefaultCentreFrequencyFor(m.Mode) is null);
        if (baseband is not null)
        {
            throw new InvalidDataException(
                $"modem {baseband.SubChannel} ({baseband.Mode}) is a baseband mode and cannot use \"rfFrequency\": "
                + "set its audio \"frequency\" instead, or give it a channel of its own.");
        }

        // Each modem's allowed range is measured once, off the modem, here.
        Dictionary<int, (double MinHz, double MaxHz)?> ranges =
            modems.ToDictionary(m => m.SubChannel, m => CentreRangeOf(m, dspRate));
        var slots = modems
            .Select(m => new RfSlot(
                m.SubChannel, m.Mode, m.RfFrequency!.Value, WidthOf(m, dspRate),
                // ARDOP is shifted to wherever it is put, so it moves like a variable-centre mode.
                FixedCentreHz: DaemonConfig.IsArdop(m.Mode) || ModemCatalog.AcceptsCentreFrequency(m.Mode)
                    ? null
                    : ModemCatalog.DefaultCentreFrequencyFor(m.Mode),
                // The modem's own limit, asked of the catalogue (which asks the wrapper that
                // enforces it) rather than copied here.
                MinCentreHz: ranges[m.SubChannel]?.MinHz,
                MaxCentreHz: ranges[m.SubChannel]?.MaxHz))
            .ToList();

        RfPlan.Result plan = RfPlan.Solve(
            slots, sideband, pinnedDialHz,
            Passband.Fit(slots, passbandCeilingHz ?? Passband.Nominal.HighHz));

        // Hand the answer back to the modems as the audio centre each now needs - except a modem
        // whose centre was never ours to set. A spec-fixed mode is already on the centre the plan
        // was built around, and writing one back would be rejected at start-up as an override of a
        // centre that cannot be overridden.
        foreach (PlannedModem planned in plan.Modems.Where(p => p.Slot.FixedCentreHz is null))
        {
            modems.Single(m => m.SubChannel == planned.Slot.SubChannel).Frequency = planned.AudioCentreHz;
        }

        return plan;
    }

    /// <summary>
    /// Plans each <see cref="ModemConfig.TransmitOnlyUnderLease"/> modem as if it were the only
    /// modem in the plan, setting its audio centre, and returns the plan by sub-channel: the dial
    /// the rig is tuned to while the modem holds a lease.
    /// </summary>
    internal static Dictionary<int, RfPlan.Result> PlanLeaseOnly(
        IReadOnlyList<ModemConfig> modems, string sideband, int dspRate, double? passbandCeilingHz = null)
    {
        var plans = new Dictionary<int, RfPlan.Result>();
        foreach (ModemConfig modem in modems.Where(m => m.TransmitOnlyUnderLease))
        {
            // Planned on a copy that is not flagged, so the one modem goes through the ordinary
            // planner, and the answer written back as the audio centre it will run at.
            ModemConfig alone = new()
            {
                SubChannel = modem.SubChannel, Mode = modem.Mode, RfFrequency = modem.RfFrequency,
                Bandwidth = modem.Bandwidth, Frequency = null,
            };
            RfPlan.Result plan = Plan([alone], sideband, null, dspRate, passbandCeilingHz)!;
            if (alone.Frequency is double centre)
            {
                modem.Frequency = centre;
            }

            plans[modem.SubChannel] = plan;
        }

        return plans;
    }

    private static (double MinHz, double MaxHz)? CentreRangeOf(ModemConfig modem, int dspRate)
    {
        if (DaemonConfig.IsArdop(modem.Mode))
        {
            return null;
        }

        try
        {
            return ModemCatalog.AudioCentreRange(modem.Mode, dspRate);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// How wide to plan for a modem: what it says, else what it measures, else a nominal figure
    /// when it will not tell us. ARDOP is asked for nothing - it has no fixed answer to give.
    /// </summary>
    internal static double WidthOf(ModemConfig modem, int dspRate)
    {
        if (modem.Bandwidth is double stated)
        {
            return stated;
        }

        if (DaemonConfig.IsArdop(modem.Mode))
        {
            return ArdopWidestHz;
        }

        if (DaemonConfig.IsOfdmFm(modem.Mode))
        {
            return StationFactory.OfdmFmWidthHz(modem);
        }

        try
        {
            // Built at the mode's own default centre: occupied width does not depend on where
            // the mode is centred, and the centre is what we are trying to work out.
            IModem probe = ModemCatalog.Create(modem.Mode, dspRate, _ => { });
            if (ModemBandProbe.TryMeasure(probe, dspRate, out double low, out double high))
            {
                return high - low;
            }
        }
        catch (ArgumentException)
        {
            // Unknown mode: reported separately and far more usefully by the modem loop.
        }

        // A mode that will not render a probe frame still has to be placed somewhere; assume a
        // narrow one rather than silently treating it as zero-width.
        return 500;
    }

    /// <summary>
    /// The transmit-filter high cut a plan needs, in Hz: the top of the highest modem plus a
    /// little margin, on a round step. The low cut is not settable through the station API.
    /// </summary>
    internal static int TransmitFilterHighHz(RfPlan.Result plan)
    {
        double highestEdge = plan.Modems.Max(m => m.AudioCentreHz + (m.Slot.BandwidthHz / 2));
        return HighCutClearing(highestEdge);
    }

    /// <summary>
    /// The high cut clearing an audio band that ends at <paramref name="highestEdgeHz"/>: a
    /// little margin above it, rounded up to a 50 Hz step so the number reads like a setting
    /// rather than a measurement. Shared with <see cref="TransmitFilterPlan"/>, which asks the
    /// same question of a station placed by audio centre instead of by band plan.
    /// </summary>
    internal static int HighCutClearing(double highestEdgeHz) =>
        (int)(Math.Ceiling((highestEdgeHz + MarginHz) / 50) * 50);

    /// <summary>
    /// The counterpart below: the low cut clearing an audio band that starts at
    /// <paramref name="lowestEdgeHz"/>, floored at zero because a negative cut-off is not a thing
    /// and a modem sitting near DC only wants the filter out of its way.
    /// </summary>
    internal static int LowCutClearing(double lowestEdgeHz) =>
        Math.Max(0, (int)(Math.Floor((lowestEdgeHz - MarginHz) / 50) * 50));

    /// <summary>Headroom above the highest modem, so the filter skirt is not on top of it.</summary>
    private const double MarginHz = 200;

    /// <summary>The start-up report: the dial, and where each modem landed.</summary>
    /// <param name="radioIsSelfTuning">
    /// True when the daemon is setting the dial itself (a headless Flex), so the operator is
    /// told what happened rather than told to go and do it.
    /// </param>
    internal static void Report(RfPlan.Result plan, TextWriter output, bool radioIsSelfTuning = false)
    {
        if (plan.IsFm)
        {
            output.WriteLine(
                $"band plan: channel {RfPlan.Mhz(plan.DialHz)} FM"
                + (radioIsSelfTuning ? "" : ", set your radio to this"));
            return;
        }

        output.WriteLine(
            $"band plan: dial {RfPlan.Mhz(plan.DialHz)} {plan.Sideband.ToUpperInvariant()}"
            + (radioIsSelfTuning ? ", " : ", set your radio to this; ")
            + string.Join(", ", plan.Modems.Select(m => $"{m.Slot.Mode} at {m.AudioCentreHz:F0} Hz audio")));
    }
}
