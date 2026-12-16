using System;

namespace Huginn.Models;

/// <summary>The newest deploy, as the tag it left on the server's repository says.</summary>
/// <param name="Commit">The commit the tag points at, empty when not known.</param>
public sealed record Deploy(string Tag, DateTimeOffset At, string Commit = "");
