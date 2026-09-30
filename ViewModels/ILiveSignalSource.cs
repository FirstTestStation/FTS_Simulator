namespace FTS_Simulator.ViewModels
{
    /// <summary>
    /// Common contract for anything that can be "probed" by a Scope channel or a DMM —
    /// AWG, PSU, and eventually DAC/Digital IO/etc. Each implementor exposes a plain
    /// scalar reading; how that reading gets there (a regulated PSU output, an AWG's
    /// instantaneous level, a DAC setpoint, a GPIO's logic level...) is up to it.
    ///
    /// A source with genuinely richer behavior (like AwgChannel's real waveform) can
    /// still be special-cased by consumers via a type check (see ScopeViewModel.
    /// UpdateTraces) — this interface only guarantees the lowest common denominator
    /// every source can provide, so ANY of them can at least drive a DMM reading or a
    /// flat-line Scope trace without the consumer needing to know its concrete type.
    /// </summary>
    public interface ILiveSignalSource
    {
        /// <summary>Instantaneous voltage reading, in Volts.</summary>
        double Voltage { get; }

        /// <summary>Instantaneous current reading, in Amps. 0 for sources that don't
        /// model current (e.g. an AWG, which isn't current-limited in this simulator).</summary>
        double Current { get; }

        /// <summary>True if this source is actually live right now (output enabled,
        /// not faulted) — false means "nothing real to read", same as an unplugged
        /// probe, and consumers should fall back to their own idle/no-signal display.</summary>
        bool IsLive { get; }
    }
}
