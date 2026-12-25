namespace MagickSharp;

/// <summary>Raised for invalid input, corrupt files and unsupported operations.</summary>
public class MagickException : Exception
{
    public MagickException(string message) : base(message) { }
    public MagickException(string message, Exception inner) : base(message, inner) { }
}
