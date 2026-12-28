# C#

## Project specifics
- `TextWriter.Synchronized` makes each `WriteLine` atomic, enough to interleave lines from several threads on one writer.
- Scan large string sets (tens of thousands) with `HashSet<string>.GetAlternateLookup<ReadOnlySpan<char>>()` span lookups, not a regex alternation.
