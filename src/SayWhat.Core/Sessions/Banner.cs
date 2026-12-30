using SayWhat.Core.Models;

namespace SayWhat.Core.Sessions;

public sealed record Banner(BannerKind Kind, IReadOnlyList<ReferenceItem> Missing);
