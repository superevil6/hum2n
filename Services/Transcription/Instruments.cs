using System.Collections.Generic;

namespace hum2n.Services.Transcription;

public enum SynthMode
{
    Additive,
    Fm,
    Pulse,
}

/// <summary>
/// One voice = the synthesis parameters for a single instrument.
/// <see cref="MidiSynthesizer"/> dispatches on <see cref="Mode"/> to choose
/// between additive harmonic synthesis and 2-operator FM synthesis.
/// </summary>
public sealed record InstrumentVoice(
    string Name,
    SynthMode Mode,
    float[] HarmonicAmps,
    // Carrier (or main) envelope, shared by both modes.
    float AttackSeconds,
    float DecaySeconds,
    float SustainLevel,
    float ReleaseSeconds,
    float Distortion,
    float Gain,
    // FM-specific (ignored when Mode == Additive).
    float ModulatorRatio,
    float ModulatorIndex,
    float ModulatorAttackSeconds,
    float ModulatorDecaySeconds,
    float ModulatorSustain,
    // Pulse-specific (ignored unless Mode == Pulse). 0.5 = square wave.
    float PulseDutyCycle = 0.5f)
{
    public override string ToString() => Name;
}

public static class Instruments
{
    /// <summary>
    /// Acoustic-piano-ish: bright attack with a strong fundamental + a handful of
    /// fast-rolloff harmonics, long natural decay all the way to silence.
    /// </summary>
    public static readonly InstrumentVoice Piano = new(
        Name: "Piano",
        Mode: SynthMode.Additive,
        HarmonicAmps: [1.0f, 0.55f, 0.28f, 0.14f, 0.07f],
        AttackSeconds: 0.003f,
        DecaySeconds: 2.0f,
        SustainLevel: 0.0f,
        ReleaseSeconds: 0.08f,
        Distortion: 0f,
        Gain: 0.55f,
        ModulatorRatio: 0f,
        ModulatorIndex: 0f,
        ModulatorAttackSeconds: 0f,
        ModulatorDecaySeconds: 0f,
        ModulatorSustain: 0f);

    /// <summary>
    /// Electric guitar (overdriven-ish): rich harmonic content closer to a
    /// sawtooth, medium attack, sustained body, long ring-out after note-off,
    /// soft-clip distortion for the characteristic "edge".
    /// </summary>
    public static readonly InstrumentVoice ElectricGuitar = new(
        Name: "Electric Guitar",
        Mode: SynthMode.Additive,
        HarmonicAmps: [1.0f, 0.35f, 0.5f, 0.2f, 0.3f, 0.15f, 0.22f, 0.12f],
        AttackSeconds: 0.008f,
        DecaySeconds: 0.18f,
        SustainLevel: 0.65f,
        ReleaseSeconds: 0.55f,
        Distortion: 0.45f,
        Gain: 0.45f,
        ModulatorRatio: 0f,
        ModulatorIndex: 0f,
        ModulatorAttackSeconds: 0f,
        ModulatorDecaySeconds: 0f,
        ModulatorSustain: 0f);

    /// <summary>
    /// Sega Genesis-style FM lead: 2-operator FM with a 2:1 modulator/carrier
    /// ratio and a fast-decaying modulator envelope. The modulator envelope
    /// dynamically attenuates the modulation index over the note, which gives
    /// the bright-attack/mellower-body timbre evolution that's the signature
    /// of YM2612 patches (Sonic, Streets of Rage, Phantasy Star, etc.).
    /// </summary>
    public static readonly InstrumentVoice GenesisFmLead = new(
        Name: "Genesis FM Lead",
        Mode: SynthMode.Fm,
        HarmonicAmps: [],
        AttackSeconds: 0.004f,
        DecaySeconds: 0.35f,
        SustainLevel: 0.55f,
        ReleaseSeconds: 0.18f,
        Distortion: 0f,
        Gain: 0.55f,
        ModulatorRatio: 2.0f,
        ModulatorIndex: 4.5f,
        ModulatorAttackSeconds: 0.003f,
        ModulatorDecaySeconds: 0.4f,
        ModulatorSustain: 0.25f);

    /// <summary>
    /// NES Ricoh 2A03 pulse-wave lead: 25% duty cycle (the bright, nasal
    /// "videogame" tone — Mario's main theme, Mega Man, Castlevania). Near-
    /// instant attack, strong sustain, quick release — classic chiptune envelope.
    /// </summary>
    public static readonly InstrumentVoice NesPulse = new(
        Name: "NES Pulse",
        Mode: SynthMode.Pulse,
        HarmonicAmps: [],
        AttackSeconds: 0.002f,
        DecaySeconds: 0.08f,
        SustainLevel: 0.85f,
        ReleaseSeconds: 0.04f,
        Distortion: 0f,
        Gain: 0.32f,
        ModulatorRatio: 0f,
        ModulatorIndex: 0f,
        ModulatorAttackSeconds: 0f,
        ModulatorDecaySeconds: 0f,
        ModulatorSustain: 0f,
        PulseDutyCycle: 0.25f);

    public static readonly IReadOnlyList<InstrumentVoice> All =
        [Piano, ElectricGuitar, GenesisFmLead, NesPulse];
}
