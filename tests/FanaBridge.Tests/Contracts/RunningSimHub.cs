using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using GameReaderCommon;
using SimHub.Plugins;
using Xunit;

namespace FanaBridge.Tests.Contracts
{
    /// <summary>
    /// The least of a running SimHub that its own classes need to work in a
    /// test: a current plugin manager, with no game. Nothing is initialized, so
    /// no plugin is loaded and no thread started. Puts back what was there.
    /// </summary>
    internal sealed class RunningSimHub : IDisposable
    {
        private readonly FieldInfo _instance = FieldHolding(typeof(PluginManager), BindingFlags.Static);
        private readonly object? _before;

        public RunningSimHub()
        {
            // SimHub's Profile type can't initialize without this directory,
            // which every install has next to the exe.
            Directory.CreateDirectory(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "JavascriptExtensions"));

            var manager = new PluginManager();
            FieldHolding(typeof(IGameManager), BindingFlags.Instance)
                .SetValue(manager, new NoGame().GetTransparentProxy());

            _before = _instance.GetValue(null);
            _instance.SetValue(null, manager);
            try
            {
                Assert.Same(manager, PluginManager.GetInstance());
            }
            catch
            {
                Dispose(); // Nobody else will: the caller never gets this object.
                throw;
            }
        }

        public void Dispose() => _instance.SetValue(null, _before);

        // Found by type: SimHub has no public way to set these, and their names are its own.
        private static FieldInfo FieldHolding(Type type, BindingFlags scope)
        {
            var fields = typeof(PluginManager)
                .GetFields(scope | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(f => f.FieldType == type).ToList();
            Assert.True(fields.Count == 1,
                $"Test setup, not necessarily a SimHub problem: expected one {scope} {type.Name} field on " +
                $"PluginManager to stand in for a running SimHub, found {fields.Count}. Update RunningSimHub.");
            return fields[0];
        }

        /// <summary>An IGameManager that answers everything with an empty value.</summary>
        private sealed class NoGame : RealProxy
        {
            public NoGame() : base(typeof(IGameManager)) { }

            public override IMessage Invoke(IMessage msg)
            {
                var call = (IMethodCallMessage)msg;
                var type = ((MethodInfo)call.MethodBase).ReturnType;
                object? value = type == typeof(string) ? ""
                    : type.IsValueType && type != typeof(void) ? Activator.CreateInstance(type)
                    : null;
                return new ReturnMessage(value, null, 0, call.LogicalCallContext, call);
            }
        }
    }
}
