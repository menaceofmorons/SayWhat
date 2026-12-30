namespace SayWhat.Core.SessionLogs;

public sealed record SessionLogInfo(
    string Folder,
    string EveLogFilePath,
    string ChannelName,
    string Pilot,
    string SayWhatVersion,
    string TargetLanguage);
