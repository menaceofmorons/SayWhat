using SayWhat.Core.Models;

namespace SayWhat.Core.Sessions;

public sealed record TranslationState(bool Enabled, IReadOnlyList<ReferenceItem> Missing);
