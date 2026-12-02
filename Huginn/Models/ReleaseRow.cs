namespace Huginn.Models;

/// <summary>People who hit any event on one release of one project on one operating system.</summary>
public sealed record ReleaseRow(string Project, string Release, string Platform, int Users);
