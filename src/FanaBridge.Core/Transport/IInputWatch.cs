using System;

namespace FanaBridge.Core.Transport
{
    /// <summary>A running read of input reports; disposing it stops the reads.</summary>
    public interface IInputWatch : IDisposable
    {
        /// <summary>False once the reads have stopped, for any reason.</summary>
        bool IsAlive { get; }
    }
}
