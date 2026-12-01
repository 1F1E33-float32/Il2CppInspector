using System.Collections.Immutable;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Frontends;

/// <summary>Translation coverage; Translated describes native IR, not recovered managed behavior.</summary>
public enum TranslationStatus
{
    Translated,
    NoBody,
    Unsupported,
}

/// <summary>A limitation associated with an original image address.</summary>
public sealed record TranslationDiagnostic(ulong Address, string Message);

/// <summary>Only Translated results contain a body; unsupported translations never expose an incomplete executable body.</summary>
public sealed record TranslationResult(TranslationStatus Status, IrMethodBody Body, ImmutableArray<TranslationDiagnostic> Diagnostics);
