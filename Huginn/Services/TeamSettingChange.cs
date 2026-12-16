namespace Huginn.Services;

/// <summary>One setting an import would change, as it is now and as the export has it.</summary>
public sealed record TeamSettingChange(string Setting, string Before, string After);
