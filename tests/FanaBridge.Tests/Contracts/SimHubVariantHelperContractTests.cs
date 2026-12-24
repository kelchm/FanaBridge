using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using FanaBridge.ControlMapper;
using SimHub.Plugins.OutputPlugins.ControlRemapper.Variants;
using Xunit;

namespace FanaBridge.Tests.Contracts
{
    /// <summary>
    /// What <see cref="ControlMapperBridge"/> relies on SimHub's own
    /// <c>VariantHelper</c> to do with the provider list, checked against the real
    /// class. <see cref="ControlMapperMembers.Check(Type)"/> covers names and types; the
    /// bridge's own half is tested against fakes in <c>Plugin/ControlMapper</c>.
    /// </summary>
    /// <remarks>
    /// Never call the helper's <c>Start()</c> here: SimHub's own providers start threads
    /// and open wheelbases. These tests publish their own list, as the bridge does.
    /// </remarks>
    public class SimHubVariantHelperContractTests
    {
        private const int VendorId = FanaBridgeVariantProvider.FanatecVendorId;
        private const int ProductId = 0x0020;

        [Fact]
        public void Lookup_TakesTheFirstAnswerInListOrder()
        {
            var helper = new RealVariantHelper();
            var stock = new StockProvider();
            var ours = new FanaBridgeVariantProvider { ResolveVariant = (vid, pid) => ForOurBase(vid, pid, "ours") };
            helper.Publish(stock, ours);

            stock.Answer = "stock";
            AssertAnswer("stock", helper.GetVariant(VendorId, ProductId),
                "SimHub's own provider must win for a wheel it recognizes; otherwise users' existing mappings change key");

            stock.Answer = null;
            AssertAnswer("ours", helper.GetVariant(VendorId, ProductId),
                "our provider, last in the list, must be asked when SimHub's own answers null");

            ours.IsActive = false;
            AssertAnswer(null, helper.GetVariant(VendorId, ProductId),
                "a null from every provider must mean no variant; turning the integration off relies on it");
        }

        [Fact]
        public void Lookup_SeesWhatChangedSinceTheLastOne()
        {
            var helper = new RealVariantHelper();
            string rim = "first rim";
            var ours = new FanaBridgeVariantProvider { ResolveVariant = (vid, pid) => ForOurBase(vid, pid, rim) };

            helper.Publish(new StockProvider());
            AssertAnswer(null, helper.GetVariant(VendorId, ProductId), "nothing has answered yet");

            helper.Publish(new StockProvider(), ours);
            AssertAnswer("first rim", helper.GetVariant(VendorId, ProductId),
                "a list the bridge swaps in must be used by the next lookup; otherwise our provider is never asked");

            // SimHub never subscribes to our provider's VariantChanged, so it cannot
            // know that an answer it kept is out of date.
            rim = "second rim";
            AssertAnswer("second rim", helper.GetVariant(VendorId, ProductId),
                "each lookup must ask our provider again; otherwise a swapped rim keeps the previous rim's mappings");
        }

        [Fact]
        public void Stop_DropsTheList_AndReleasesProvidersUnderTheBridgesMonitor()
        {
            var helper = new RealVariantHelper();
            bool monitorHeld = false;
            var stock = new StockProvider { Released = () => monitorHeld |= Monitor.IsEntered(helper.Type) };
            helper.Publish(stock, new FanaBridgeVariantProvider());

            helper.Stop();

            Assert.True(helper.Providers == null,
                "VariantHelper.Stop() left a provider list behind. ControlMapperBridge.EnsureRegistered takes a "
                + "null list to mean \"Recognize Individual Wheels\" is off, and would now register while it is off.");
            Assert.True(monitorHeld,
                "VariantHelper.Stop() did not release its providers while holding typeof(VariantHelper), the monitor "
                + "ControlMapperBridge.EnsureRegistered swaps the list under. If SimHub now guards the list with "
                + "something else, a swap can race Stop() and put back a list of disposed providers: see _vhLockType.");
        }

        // Answers only for the ids looked up, as a real provider does.
        private static string? ForOurBase(int vendorId, int productId, string? answer)
            => vendorId == VendorId && productId == ProductId ? answer : null;

        private static void AssertAnswer(string? expected, string? actual, string assumption)
            => Assert.True(expected == actual,
                $"SimHub's VariantHelper.GetVariant answered {actual ?? "null"}, expected {expected ?? "null"}: "
                + assumption + ". Compare it with the design notes on ControlMapperBridge.");

        /// <summary>
        /// SimHub's real helper, reached through the lookups the bridge uses. Beyond
        /// those it needs three things the bridge does not name, because SimHub is the
        /// one that calls them: the constructor, <c>GetVariant</c> and <c>Stop</c>.
        /// </summary>
        private sealed class RealVariantHelper
        {
            private readonly object _helper;
            private readonly FieldInfo _providers;

            public Type Type { get; }
            public Func<int, int, string?> GetVariant { get; }
            public Action Stop { get; }
            public object? Providers => _providers.GetValue(_helper);

            public RealVariantHelper()
            {
                // From SimHub's assembly: this one has a fake plugin under the same full name.
                Type plugin = ControlMapperMembers.PluginType(typeof(IVariantProvider).Assembly);
                Type = ControlMapperMembers.VariantHelperField(
                    ControlMapperMembers.RemapperWorkerField(plugin).FieldType).FieldType;
                _providers = ControlMapperMembers.VariantProvidersField(Type);

                Type settingsType = ControlMapperMembers.PluginSettingsField(plugin).FieldType;
                object settings = Activator.CreateInstance(settingsType);
                ControlMapperMembers.Property(settingsType, ControlMapperMembers.RecognizeIndividualWheels)
                    .SetValue(settings, true);

                _helper = Require(Type.GetConstructor(new[] { settingsType }), "a constructor taking the settings")
                    .Invoke(new[] { settings });
                GetVariant = (Func<int, int, string?>)Require(
                        Type.GetMethod("GetVariant", new[] { typeof(int), typeof(int) }), "GetVariant(int, int)")
                    .CreateDelegate(typeof(Func<int, int, string?>), _helper);
                Stop = (Action)Require(Type.GetMethod("Stop", Type.EmptyTypes), "Stop()")
                    .CreateDelegate(typeof(Action), _helper);
            }

            /// <summary>Swaps in a new list, as the bridge does.</summary>
            public void Publish(params IVariantProvider[] providers)
                => _providers.SetValue(_helper, new List<IVariantProvider>(providers));

            private static T Require<T>(T? member, string description) where T : class
            {
                Assert.True(member != null,
                    "SimHub's VariantHelper no longer has " + description + ". The bridge does not call it, so this "
                    + "may be harmless: find what replaced it, check the bridge's design notes still hold, update this test.");
                return member!;
            }
        }

        /// <summary>Stands in for one of SimHub's own providers.</summary>
        private sealed class StockProvider : IVariantProvider, IDisposable
        {
            public string? Answer { get; set; }

            /// <summary>Called when SimHub unsubscribes from or disposes the provider.</summary>
            public Action? Released { get; set; }

            public string GetVariant(int vendorid, int productid) => ForOurBase(vendorid, productid, Answer)!;
            public event EventHandler VariantChanged { add { } remove => Released?.Invoke(); }
            public void Dispose() => Released?.Invoke();
        }
    }
}
