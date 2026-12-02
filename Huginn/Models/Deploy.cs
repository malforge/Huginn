using System;

namespace Huginn.Models;

/// <summary>The newest deploy, as the tag it left on the server's repository says.</summary>
public sealed record Deploy(string Tag, DateTimeOffset At);
