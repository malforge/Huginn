namespace Huginn.Models;

/// <summary>How bad things are, in the order they get worse.</summary>
public enum HealthLevel
{
    /// <summary>Nothing judged is wrong.</summary>
    Green,

    /// <summary>Something is wrong and someone is on it, or it is slipping without yet being bad.</summary>
    Amber,

    /// <summary>Something is bad and nobody is on it.</summary>
    Red,
}
