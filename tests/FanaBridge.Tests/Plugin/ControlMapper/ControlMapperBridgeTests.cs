using System.Collections.Generic;
using FanaBridge.ControlMapper;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Settings;
using SimHub.Plugins.OutputPlugins.ControlRemapper.Variants;
using Xunit;

namespace FanaBridge.Tests.Plugin.ControlMapper
{
    /// <summary>
    /// Exercises <see cref="ControlMapperBridge"/>'s reflection plumbing against
    /// hand-built doubles that mirror the exact shape the bridge reflects into
    /// (a <c>ControlMapperPlugin</c> with an internal <c>remapperWorker</c> →
    /// <c>variantHelper</c> → private <c>VariantProviders</c> list, and an
    /// internal <c>UpdateControllerList()</c>). The doubles carry the same member
    /// names the bridge looks up, so these tests catch a regression in the
    /// bridge's walk without needing SimHub or hardware.
    ///
    /// The fake <c>ControlMapperPlugin</c> is created via reflection
    /// (<see cref="CmFake.NewPlugin"/>) rather than by name, so the test code
    /// never references the type that intentionally shadows SimHub's real one.
    /// </summary>
    public class ControlMapperBridgeTests
    {
        private static (ControlMapperBridge bridge, FakePluginManager pm, FakeVariantHelper helper, FakeRemapperWorker worker)
            NewSetup(bool listInitialized = true, IVariantProvider? stock = null)
        {
            IFakeControlMapper cm = CmFake.NewPlugin();
            if (listInitialized)
            {
                cm.Worker.Helper.InitList();
                if (stock != null) cm.Worker.Helper.Snapshot().Add(stock);
            }
            else
            {
                cm.Worker.Helper.NullList();
            }
            return (new ControlMapperBridge(), new FakePluginManager(cm), cm.Worker.Helper, cm.Worker);
        }

        [Fact]
        public void EnsureRegistered_AppendsProviderAfterStock_AndReEnumerates()
        {
            var stock = new FakeStockProvider("FS_WHEEL_SWTYPE_PSWBMW");
            var (bridge, pm, helper, worker) = NewSetup(stock: stock);

            bool ok = bridge.EnsureRegistered(pm);

            Assert.True(ok);
            Assert.True(bridge.IsRegistered);
            Assert.False(bridge.IsGivenUp);

            List<IVariantProvider> list = helper.Snapshot();
            Assert.Equal(2, list.Count);
            Assert.Same(stock, list[0]);                       // stock stays ahead (wins)
            Assert.IsType<FanaBridgeVariantProvider>(list[1]); // ours appended last (gap-filler)
            Assert.Equal(1, worker.UpdateControllerListCalls); // re-keyed attached rim once
        }

        [Fact]
        public void EnsureRegistered_IsIdempotent()
        {
            var (bridge, pm, helper, worker) = NewSetup(stock: new FakeStockProvider("x"));

            Assert.True(bridge.EnsureRegistered(pm));
            Assert.True(bridge.EnsureRegistered(pm));   // second call: no-op

            Assert.Equal(2, helper.Snapshot().Count);          // not double-added
            Assert.Equal(1, worker.UpdateControllerListCalls); // not re-enumerated again
        }

        [Fact]
        public void EnsureRegistered_NullProviderList_IsNoOp()
        {
            // Mirrors "Recognize Individual Wheels" being off (worker Stop()'d the list).
            var (bridge, pm, helper, worker) = NewSetup(listInitialized: false);

            bool ok = bridge.EnsureRegistered(pm);

            Assert.False(ok);
            Assert.False(bridge.IsRegistered);
            Assert.False(bridge.IsGivenUp);              // not a failure — nothing to do yet
            Assert.Null(helper.Snapshot());
            Assert.Equal(0, worker.UpdateControllerListCalls);
        }

        [Fact]
        public void EnsureRegistered_RecoversAfterEviction()
        {
            var stock = new FakeStockProvider("x");
            var (bridge, pm, helper, worker) = NewSetup(stock: stock);
            Assert.True(bridge.EnsureRegistered(pm));

            // Simulate VariantHelper.Stop()+Start() rebuilding the list without us.
            helper.ResetToStockOnly(stock);
            Assert.Single(helper.Snapshot());

            Assert.True(bridge.EnsureRegistered(pm));   // re-appends
            Assert.Equal(2, helper.Snapshot().Count);
            Assert.Same(stock, helper.Snapshot()[0]);
            Assert.IsType<FanaBridgeVariantProvider>(helper.Snapshot()[1]);
            Assert.Equal(2, worker.UpdateControllerListCalls); // re-enumerated again on re-add
        }

        private static int CountFanaBridge(List<IVariantProvider> list)
        {
            int n = 0;
            foreach (var p in list) if (p is FanaBridgeVariantProvider) n++;
            return n;
        }

        /// <summary>A provider list whose enumeration throws, to make a rebuild fail.</summary>
        private sealed class UnreadableProviderList : List<IVariantProvider>, System.Collections.IEnumerable
        {
            /// <summary>Runs as the bridge starts reading the list, just before the
            /// read fails, standing in for a lookup that races the registration.</summary>
            public System.Action? OnRead;

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
            {
                OnRead?.Invoke();
                throw new System.InvalidOperationException("simulated read failure");
            }
        }

        private static void AssertInertPlaceholder(IVariantProvider p)
        {
            Assert.IsNotType<FanaBridgeVariantProvider>(p);
            Assert.IsNotType<FakeStockProvider>(p);
            Assert.Null(p.GetVariant(FanaBridgeVariantProvider.FanatecVendorId, 0x0020));
        }

        [Fact]
        public void EnsureRegistered_ReusesTrailingStaleFanaBridgeSlot()
        {
            var stock = new FakeStockProvider("x");
            var (bridge, pm, helper, worker) = NewSetup(stock: stock);
            // A previous plugin instance left its own provider behind, last.
            var stale = new FanaBridgeVariantProvider();
            helper.Snapshot().Add(stale);
            List<IVariantProvider> before = helper.Snapshot();

            Assert.True(bridge.EnsureRegistered(pm));

            // Ours takes the stale provider's slot in a newly published list: same
            // length, never shorter (#132). The old list may still be mid-lookup, so
            // its slot must not be overwritten in place.
            List<IVariantProvider> published = helper.Snapshot();
            Assert.NotSame(before, published);
            Assert.Equal(2, before.Count);
            Assert.Same(stale, before[1]);
            Assert.Equal(2, published.Count);
            Assert.Same(stock, published[0]);
            Assert.IsType<FanaBridgeVariantProvider>(published[1]);
            Assert.NotSame(stale, published[1]);
            Assert.Equal(1, CountFanaBridge(published));
        }

        [Fact]
        public void EnsureRegistered_ReadFails_NeverActivatesProvider()
        {
            var stock = new FakeStockProvider("x");
            var (bridge, pm, helper, worker) = NewSetup(stock: stock);
            Assert.True(bridge.EnsureRegistered(pm));
            var ours = (FanaBridgeVariantProvider)helper.Snapshot()[1];
            bridge.Unregister();

            // Reading the list throws. A lookup racing that read must not find ours active.
            bool? activeDuringRead = null;
            var unreadable = new UnreadableProviderList { stock, ours };
            unreadable.OnRead = () => activeDuringRead = ours.IsActive;
            helper.Replace(unreadable);

            Assert.False(bridge.EnsureRegistered(pm));

            Assert.False(activeDuringRead);
            Assert.False(ours.IsActive);
            Assert.False(bridge.IsRegistered);
            Assert.Same(unreadable, helper.Snapshot());        // nothing published
            Assert.Equal(1, worker.UpdateControllerListCalls); // no re-enumerate for a failed registration
        }

        [Fact]
        public void EnsureRegistered_OursNotLast_LeavesPlaceholderAndAppends()
        {
            var stock = new FakeStockProvider("x");
            var other = new FakeStockProvider("y");
            var (bridge, pm, helper, worker) = NewSetup(stock: stock);
            Assert.True(bridge.EnsureRegistered(pm));
            var ours = helper.Snapshot()[1];
            helper.Snapshot().Add(other); // [stock, ours, other]

            Assert.True(bridge.EnsureRegistered(pm));

            // [stock, inert, other, ours]: every entry keeps its slot and ours goes last.
            List<IVariantProvider> list = helper.Snapshot();
            Assert.Equal(4, list.Count);
            Assert.Same(stock, list[0]);
            AssertInertPlaceholder(list[1]);
            Assert.Same(other, list[2]);
            Assert.Same(ours, list[3]);
            Assert.Equal(1, CountFanaBridge(list));
        }

        [Fact]
        public void EnsureRegistered_Rebuild_PublishesNewList_LeavesOldUnmodified()
        {
            var stock = new FakeStockProvider("x");
            var (bridge, pm, helper, worker) = NewSetup(stock: stock);
            List<IVariantProvider> before = helper.Snapshot();

            Assert.True(bridge.EnsureRegistered(pm));

            // A lookup in progress may still be walking the old list, so it must be
            // swapped out, never mutated.
            Assert.NotSame(before, helper.Snapshot());
            Assert.Single(before);
            Assert.Same(stock, before[0]);
        }

        [Fact]
        public void RepeatedPluginReloads_DoNotGrowTheList()
        {
            var stock = new FakeStockProvider("x");
            var (bridge, pm, helper, worker) = NewSetup(stock: stock);
            Assert.True(bridge.EnsureRegistered(pm));

            // Each reload: the old instance retires, and a new bridge registers against
            // the same retained Control Mapper list.
            for (int i = 0; i < 3; i++)
            {
                bridge.Retire();
                bridge = new ControlMapperBridge();
                Assert.True(bridge.EnsureRegistered(pm));

                List<IVariantProvider> list = helper.Snapshot();
                Assert.Equal(2, list.Count);
                Assert.Same(stock, list[0]);
                Assert.True(((FanaBridgeVariantProvider)list[1]).IsActive);
                Assert.Equal(1, CountFanaBridge(list));
            }
        }

        [Fact]
        public void Unregister_LeavesProviderInPlace_AndDeactivatesIt()
        {
            var stock = new FakeStockProvider("x");
            var (bridge, pm, helper, worker) = NewSetup(stock: stock);
            Assert.True(bridge.EnsureRegistered(pm));
            List<IVariantProvider> before = helper.Snapshot();
            IVariantProvider[] contents = before.ToArray();

            bridge.Unregister();

            // Control Mapper reads the list lock-free and re-reads it during a lookup,
            // so unregistering must not touch the list at all (#132).
            Assert.False(bridge.IsRegistered);
            List<IVariantProvider> list = helper.Snapshot();
            Assert.Same(before, list);
            Assert.Equal(contents, list.ToArray());
            var ours = Assert.IsType<FanaBridgeVariantProvider>(list[1]);
            Assert.False(ours.IsActive);
        }

        [Fact]
        public void Unregister_ThenEviction_EnsureRegisteredAppendsActiveProvider()
        {
            var stock = new FakeStockProvider("x");
            var (bridge, pm, helper, worker) = NewSetup(stock: stock);
            Assert.True(bridge.EnsureRegistered(pm));
            bridge.Unregister();

            // Control Mapper rebuilds its list without us while we're off.
            helper.ResetToStockOnly(stock);

            Assert.True(bridge.EnsureRegistered(pm));

            List<IVariantProvider> list = helper.Snapshot();
            Assert.Equal(2, list.Count);
            Assert.Same(stock, list[0]);
            Assert.True(Assert.IsType<FanaBridgeVariantProvider>(list[1]).IsActive);
            Assert.True(bridge.IsRegistered);
            Assert.Equal(2, worker.UpdateControllerListCalls);
        }

        [Fact]
        public void Retire_DeactivatesAndBlocksReRegistration()
        {
            var (bridge, pm, helper, worker) = NewSetup(stock: new FakeStockProvider("x"));
            Assert.True(bridge.EnsureRegistered(pm));
            List<IVariantProvider> before = helper.Snapshot();

            bridge.Retire();

            Assert.False(bridge.EnsureRegistered(pm));
            Assert.False(bridge.IsRegistered);
            Assert.False(bridge.IsGivenUp);
            Assert.Same(before, helper.Snapshot());
            Assert.False(((FanaBridgeVariantProvider)before[1]).IsActive);
            Assert.Equal(1, worker.UpdateControllerListCalls); // no re-enumerate after retiring

            // Evicted after retiring: still doesn't come back.
            helper.ResetToStockOnly(before[0]);
            Assert.False(bridge.EnsureRegistered(pm));
            Assert.Single(helper.Snapshot());
        }

        [Fact]
        public void EnsureRegistered_AfterReactivation_DoesNotReEnumerateAgain()
        {
            var (bridge, pm, helper, worker) = NewSetup(stock: new FakeStockProvider("x"));
            Assert.True(bridge.EnsureRegistered(pm));
            bridge.Unregister();
            Assert.True(bridge.EnsureRegistered(pm));    // re-activates and re-enumerates
            Assert.Equal(2, worker.UpdateControllerListCalls);

            Assert.True(bridge.EnsureRegistered(pm));    // steady state

            Assert.Equal(2, worker.UpdateControllerListCalls);
        }

        [Fact]
        public void GetVariant_AnswersOnlyWhileActive()
        {
            var (bridge, pm, helper, worker) = NewSetup(stock: new FakeStockProvider("x"));
            Assert.True(bridge.EnsureRegistered(pm));
            var ours = (FanaBridgeVariantProvider)helper.Snapshot()[1];
            ours.ResolveVariant = (vid, pid) => "FS_WHEEL_SWTYPE_TEST";

            Assert.Equal("FS_WHEEL_SWTYPE_TEST", ours.GetVariant(FanaBridgeVariantProvider.FanatecVendorId, 0x0020));

            bridge.Unregister();
            Assert.Null(ours.GetVariant(FanaBridgeVariantProvider.FanatecVendorId, 0x0020));

            Assert.True(bridge.EnsureRegistered(pm));
            Assert.Equal("FS_WHEEL_SWTYPE_TEST", ours.GetVariant(FanaBridgeVariantProvider.FanatecVendorId, 0x0020));
        }

        [Fact]
        public void DescribeResolution_MarksInactiveProviderAndPlaceholder()
        {
            var stock = new FakeStockProvider("x");
            var (bridge, pm, helper, worker) = NewSetup(stock: stock);
            helper.Snapshot().Add(new FanaBridgeVariantProvider());
            helper.Snapshot().Add(new FakeStockProvider("y"));    // [stock, stale, other]
            Assert.True(bridge.EnsureRegistered(pm));          // [stock, inert, other, ours]
            bridge.Unregister();

            string report = bridge.DescribeResolution(pm);

            Assert.Contains("Placeholder (replaced FanaBridge provider", report);
            Assert.Contains(nameof(FanaBridgeVariantProvider) + " (inactive)", report);
        }

        [Fact]
        public void EnsureRegistered_AfterUnregister_ReactivatesInPlace_AndReEnumerates()
        {
            var (bridge, pm, helper, worker) = NewSetup(stock: new FakeStockProvider("x"));
            Assert.True(bridge.EnsureRegistered(pm));
            bridge.Unregister();
            List<IVariantProvider> before = helper.Snapshot();

            Assert.True(bridge.EnsureRegistered(pm));

            Assert.True(bridge.IsRegistered);
            Assert.Same(before, helper.Snapshot());            // list untouched
            Assert.True(((FanaBridgeVariantProvider)before[1]).IsActive);
            Assert.Equal(2, worker.UpdateControllerListCalls); // rim re-keyed on re-activation
        }

        [Fact]
        public void RegisterUnregisterCycles_NeverShrinkTheList()
        {
            var (bridge, pm, helper, worker) = NewSetup(stock: new FakeStockProvider("x"));
            int last = helper.Snapshot().Count;
            for (int i = 0; i < 3; i++)
            {
                Assert.True(bridge.EnsureRegistered(pm));
                Assert.True(helper.Snapshot().Count >= last);
                last = helper.Snapshot().Count;

                bridge.Unregister();
                Assert.True(helper.Snapshot().Count >= last);
                last = helper.Snapshot().Count;
            }
            Assert.Equal(2, last); // stock + ours: cycling doesn't grow it either
        }

        [Fact]
        public void Unregister_BeforeRegister_IsSafe()
        {
            var bridge = new ControlMapperBridge();
            bridge.Unregister(); // never resolved — must not throw
            Assert.False(bridge.IsRegistered);
        }

        [Fact]
        public void EnsureRegistered_ReEnumerateThrows_StillRegistersAndDoesNotThrow()
        {
            // A failing UpdateControllerList (SimHub internal misbehaving on re-enumerate)
            // must not throw out of EnsureRegistered, nor fail the registration — the
            // provider is in the list; re-keying an already-attached rim is best-effort.
            var (bridge, pm, helper, worker) = NewSetup(stock: new FakeStockProvider("x"));
            worker.ThrowOnUpdate = true;

            bool ok = bridge.EnsureRegistered(pm); // must not throw

            Assert.True(ok);
            Assert.True(bridge.IsRegistered);
            Assert.False(bridge.IsGivenUp);
            Assert.Equal(2, helper.Snapshot().Count);          // provider still appended
            Assert.Equal(1, worker.UpdateControllerListCalls); // attempted once, threw, swallowed
        }

        [Fact]
        public void EnsureRegistered_ReEnumeratesOutsideLock_ReentrantCallDoesNotDeadlock()
        {
            var (bridge, pm, helper, worker) = NewSetup(stock: new FakeStockProvider("x"));

            // SimHub's real UpdateControllerList does a synchronous Dispatcher.Invoke to the
            // UI thread, which re-enters the bridge (IsRecognizeIndividualWheelsOn takes _sync).
            // Model that re-entry as a call from another thread: if EnsureRegistered still holds
            // _sync while re-enumerating, the re-entrant call blocks forever (the deadlock).
            bool reentrantCompleted = false;
            worker.OnUpdate = () =>
            {
                var t = System.Threading.Tasks.Task.Run(() => bridge.IsRecognizeIndividualWheelsOn(pm));
                reentrantCompleted = t.Wait(System.TimeSpan.FromSeconds(5));
            };

            bool ok = bridge.EnsureRegistered(pm);

            Assert.True(ok);
            Assert.Equal(1, worker.UpdateControllerListCalls); // re-enumerate did run
            Assert.True(reentrantCompleted,
                "re-enumerate must run outside _sync; a UI-thread re-entry deadlocks if the lock is held");
        }

        [Fact]
        public void RequestReEnumerate_RunsOutsideLock_ReentrantCallDoesNotDeadlock()
        {
            // The WheelChanged path (fires on every wheel/hub swap, converter or genuine).
            var (bridge, pm, helper, worker) = NewSetup(stock: new FakeStockProvider("x"));
            Assert.True(bridge.EnsureRegistered(pm));  // register first; the registration re-enumerate has OnUpdate=null
            worker.UpdateControllerListCalls = 0;

            bool reentrantCompleted = false;
            worker.OnUpdate = () =>
            {
                var t = System.Threading.Tasks.Task.Run(() => bridge.IsRecognizeIndividualWheelsOn(pm));
                reentrantCompleted = t.Wait(System.TimeSpan.FromSeconds(5));
            };

            bridge.RequestReEnumerate();

            Assert.Equal(1, worker.UpdateControllerListCalls);
            Assert.True(reentrantCompleted,
                "RequestReEnumerate (WheelChanged) must re-enumerate outside _sync");
        }

        [Fact]
        public void EnsureRegistered_PluginNotLoaded_QuietRetry()
        {
            var pm = new FakePluginManager(null); // GetPlugin<T>() returns null
            var bridge = new ControlMapperBridge();

            bool ok = bridge.EnsureRegistered(pm);

            Assert.False(ok);
            Assert.False(bridge.IsGivenUp); // will retry next tick, no warning logged
        }

        [Fact]
        public void EnsureRegistered_GivesUpOnce_WhenGetPluginMissing()
        {
            var pm = new FakePluginManagerNoGetPlugin();
            var bridge = new ControlMapperBridge();

            Assert.False(bridge.EnsureRegistered(pm));
            Assert.True(bridge.IsGivenUp);
            Assert.False(bridge.EnsureRegistered(pm)); // stays given-up, no retry
        }

        [Fact]
        public void DescribeResolution_ListsProviders_AndConfiguredFanatecSource()
        {
            var stock = new FakeStockProvider("FS_WHEEL_SWTYPE_CSLEPS4");
            var (bridge, pm, helper, worker) = NewSetup(stock: stock);
            Assert.True(bridge.EnsureRegistered(pm));

            var cm = (IFakeControlMapper)pm.Plugin!;
            // A configured Fanatec source (what the user added in Control Mapper).
            cm.Settings.ControllerMappings.Add(new FakeControllerSourceMapping
            {
                ControllerDescription = new FakeControllerDescription
                {
                    VendorID = 0x0EB7, ProductId = 0x0020,
                    ControllerName = "Fanatec Wheel", Variant = "FB:PHUB_PBMR"
                }
            });
            // A non-Fanatec source that must be filtered out of the report.
            cm.Settings.ControllerMappings.Add(new FakeControllerSourceMapping
            {
                ControllerDescription = new FakeControllerDescription
                {
                    VendorID = 0x1234, ProductId = 0x0001, ControllerName = "OtherPad", Variant = "z"
                }
            });

            string report = bridge.DescribeResolution(pm);

            Assert.Contains("FakeStockProvider", report);              // stock provider listed
            Assert.Contains(nameof(FanaBridgeVariantProvider), report); // ours listed
            Assert.Contains("FS_WHEEL_SWTYPE_CSLEPS4", report);        // stock's probed answer (wins)
            Assert.Contains("FB:PHUB_PBMR", report);                   // configured Fanatec source listed
            Assert.Contains("registered=True", report);
            Assert.DoesNotContain("OtherPad", report);                 // non-Fanatec filtered
        }

        [Fact]
        public void IsRecognizeIndividualWheelsOn_ReflectsTheSetting()
        {
            var (bridge, pm, helper, worker) = NewSetup(stock: new FakeStockProvider("x"));
            var cm = (IFakeControlMapper)pm.Plugin!;

            cm.Settings.RecognizeIndiviualWheels = true;
            Assert.True(bridge.IsRecognizeIndividualWheelsOn(pm));

            cm.Settings.RecognizeIndiviualWheels = false;
            Assert.False(bridge.IsRecognizeIndividualWheelsOn(pm));
        }

        [Fact]
        public void IsRecognizeIndividualWheelsOn_ControlMapperNotLoaded_ReturnsNull()
        {
            var pm = new FakePluginManager(null); // GetPlugin<T>() returns null
            var bridge = new ControlMapperBridge();

            Assert.Null(bridge.IsRecognizeIndividualWheelsOn(pm));
            Assert.False(bridge.IsGivenUp);
        }

        [Fact]
        public void TransientGetPluginFailure_QuietlyRetries_ThenRecovers()
        {
            // The plugin collection can be in flux during startup — a throwing
            // GetPlugin<T> is a transient there, and one bad tick must not kill
            // the integration for the whole session (it previously latched
            // give-up on the first throw).
            IFakeControlMapper cm = CmFake.NewPlugin();
            cm.Worker.Helper.InitList();
            cm.Settings.RecognizeIndiviualWheels = true;
            var pm = new FakePluginManagerFlaky(cm, throwsRemaining: 3);
            var bridge = new ControlMapperBridge();

            for (int i = 0; i < 3; i++)
            {
                Assert.Null(bridge.IsRecognizeIndividualWheelsOn(pm));  // failed this tick...
                Assert.False(bridge.IsGivenUp);                         // ...but not dead
            }

            Assert.True(bridge.IsRecognizeIndividualWheelsOn(pm));      // recovered
            Assert.False(bridge.IsGivenUp);
        }

        [Fact]
        public void PersistentGetPluginFailure_EscalatesToGiveUp()
        {
            // A genuine shape change fails deterministically on every call, so
            // the persistent-failure threshold still reaches give-up — the
            // escalation exists so transients don't, not so shape changes never do.
            IFakeControlMapper cm = CmFake.NewPlugin();
            cm.Worker.Helper.InitList();
            var pm = new FakePluginManagerFlaky(cm, throwsRemaining: int.MaxValue);
            var bridge = new ControlMapperBridge();

            for (int i = 0; i < ControlMapperBridge.LIVE_RESOLVE_FAILURES_BEFORE_GIVE_UP; i++)
            {
                Assert.False(bridge.IsGivenUp);
                bridge.IsRecognizeIndividualWheelsOn(pm);
            }

            Assert.True(bridge.IsGivenUp);
        }

        [Fact]
        public void SuccessBetweenFailures_ResetsTheEscalationCounter()
        {
            IFakeControlMapper cm = CmFake.NewPlugin();
            cm.Worker.Helper.InitList();
            var bridge = new ControlMapperBridge();

            // Almost reach the threshold, recover once, then fail again just as
            // long — the counter must have reset, so give-up is never latched.
            int almost = ControlMapperBridge.LIVE_RESOLVE_FAILURES_BEFORE_GIVE_UP - 1;
            var pm = new FakePluginManagerFlaky(cm, throwsRemaining: almost);
            for (int i = 0; i < almost; i++)
                bridge.IsRecognizeIndividualWheelsOn(pm);
            bridge.IsRecognizeIndividualWheelsOn(pm);      // succeeds — resets

            pm.ThrowsRemaining = almost;
            for (int i = 0; i < almost; i++)
                bridge.IsRecognizeIndividualWheelsOn(pm);

            Assert.False(bridge.IsGivenUp);
        }

        [Fact]
        public void DescribeResolution_ControlMapperNotLoaded_DoesNotThrow()
        {
            var pm = new FakePluginManager(null); // GetPlugin<T>() returns null
            var bridge = new ControlMapperBridge();

            string report = bridge.DescribeResolution(pm);

            Assert.Contains("not loaded", report);
            Assert.False(bridge.IsGivenUp);
        }

        [Fact]
        public void DescribeResolution_RecognizeIndividualWheelsOff_ReportsNullList()
        {
            var (bridge, pm, helper, worker) = NewSetup(listInitialized: false);

            string report = bridge.DescribeResolution(pm);

            Assert.Contains("Recognize Individual Wheels", report);
        }

        [Fact]
        public void StampFriendlyNames_UsesSingleSnapshot_AndPreservesUserCustomName()
        {
            var (bridge, pm, _, _) = NewSetup();
            Assert.True(bridge.EnsureRegistered(pm));

            var cm = (IFakeControlMapper)pm.Plugin!;
            var unnamedBmw = new FakeControllerDescription
            {
                VendorID = FanaBridgeVariantProvider.FanatecVendorId,
                ProductId = 0x0020,
                Variant = "FS_WHEEL_SWTYPE_PSWBMW",
                CustomName = null,
            };
            var userNamedBmw = new FakeControllerDescription
            {
                VendorID = FanaBridgeVariantProvider.FanatecVendorId,
                ProductId = 0x0020,
                Variant = "FS_WHEEL_SWTYPE_PSWBMW",
                CustomName = "My GT3 Rim",
            };
            var otherWheel = new FakeControllerDescription
            {
                VendorID = FanaBridgeVariantProvider.FanatecVendorId,
                ProductId = 0x0020,
                Variant = "FS_WHEEL_SWTYPE_PHUB_PBMR",
                CustomName = null,
            };
            cm.Settings.ControllerMappings.Add(new FakeControllerSourceMapping { ControllerDescription = unnamedBmw });
            cm.Settings.ControllerMappings.Add(new FakeControllerSourceMapping { ControllerDescription = userNamedBmw });
            cm.Settings.ControllerMappings.Add(new FakeControllerSourceMapping { ControllerDescription = otherWheel });

            var caps = new WheelCapabilities(new WheelProfile
            {
                Id = "PSWBMW",
                Name = "Podium BMW M4 GT3",
                ShortName = "BMW M4 GT3",
            });
            var snap = new WheelbaseSnapshot(
                connected: true, productId: 0x0020, productName: "Base", wheelChangeCount: 1,
                identityStable: true, baseType: 0x0C, baseCode: "CSDDPlus",
                wheelDetected: true, wheelCode: "PSWBMW", wheelWireCode: 0x16,
                isHub: false, moduleCode: null, moduleWireCode: 0,
                isSrmConverter: false, srmKitFirmware: null, capabilities: caps);

            bridge.StampFriendlyNames(snap, deviceName: null, settings: new FanatecPluginSettings());

            Assert.Equal("BMW M4 GT3", unnamedBmw.CustomName);
            Assert.Equal("My GT3 Rim", userNamedBmw.CustomName);
            Assert.Null(otherWheel.CustomName);
        }

        // ---- #150: a stamped name keeps following the device ----

        private const string BmwVariant = "FS_WHEEL_SWTYPE_PSWBMW";

        private static WheelbaseSnapshot BmwSnapshot(string shortName = "BMW M4 GT3")
        {
            var caps = new WheelCapabilities(new WheelProfile
            {
                Id = "PSWBMW",
                Name = "Podium BMW M4 GT3",
                ShortName = shortName,
            });
            return new WheelbaseSnapshot(
                connected: true, productId: 0x0020, productName: "Base", wheelChangeCount: 1,
                identityStable: true, baseType: 0x0C, baseCode: "CSDDPlus",
                wheelDetected: true, wheelCode: "PSWBMW", wheelWireCode: 0x16,
                isHub: false, moduleCode: null, moduleWireCode: 0,
                isSrmConverter: false, srmKitFirmware: null, capabilities: caps);
        }

        /// <summary>A registered bridge and one Control Mapper mapping for the BMW rim.</summary>
        private static (ControlMapperBridge bridge, FakeControllerDescription mapping) NewBmwMapping(string? customName)
        {
            var (bridge, pm, _, _) = NewSetup();
            Assert.True(bridge.EnsureRegistered(pm));
            var mapping = new FakeControllerDescription
            {
                VendorID = FanaBridgeVariantProvider.FanatecVendorId,
                ProductId = 0x0020,
                Variant = BmwVariant,
                CustomName = customName,
            };
            ((IFakeControlMapper)pm.Plugin!).Settings.ControllerMappings.Add(
                new FakeControllerSourceMapping { ControllerDescription = mapping });
            return (bridge, mapping);
        }

        private static FakeControllerDescription AddBmwMapping(FakeControllerDescription beside, string? customName)
            => new FakeControllerDescription
            {
                VendorID = beside.VendorID,
                ProductId = beside.ProductId,
                Variant = beside.Variant,
                CustomName = customName,
            };

        [Fact]
        public void StampFriendlyNames_DeviceRenamedTwice_NameFollowsBothRenames()
        {
            var (bridge, mapping) = NewBmwMapping(customName: null);
            var settings = new FanatecPluginSettings();
            var snap = BmwSnapshot();

            bridge.StampFriendlyNames(snap, deviceName: "X", settings);
            Assert.Equal("X", mapping.CustomName);

            bridge.StampFriendlyNames(snap, deviceName: "Y", settings);

            Assert.Equal("Y", mapping.CustomName);
            Assert.Equal("Y", settings.GetControlMapperStamp(BmwVariant)!.Name);
        }

        [Fact]
        public void StampFriendlyNames_ProfileShortNameChanges_NameFollows()
        {
            var (bridge, mapping) = NewBmwMapping(customName: null);
            var settings = new FanatecPluginSettings();

            bridge.StampFriendlyNames(BmwSnapshot(shortName: "BMW M4 GT3"), deviceName: null, settings);
            Assert.Equal("BMW M4 GT3", mapping.CustomName);

            bridge.StampFriendlyNames(BmwSnapshot(shortName: "M4 (my profile)"), deviceName: null, settings);

            Assert.Equal("M4 (my profile)", mapping.CustomName);
        }

        [Fact]
        public void StampFriendlyNames_StampSurvivesRestart_NameStillFollows()
        {
            var (bridge, mapping) = NewBmwMapping(customName: null);
            var settings = new FanatecPluginSettings();
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "X", settings);

            // A new session: a new bridge, and the settings as they were saved.
            var reloaded = Newtonsoft.Json.JsonConvert.DeserializeObject<FanatecPluginSettings>(
                Newtonsoft.Json.JsonConvert.SerializeObject(settings))!;
            var (nextBridge, nextMapping) = NewBmwMapping(customName: mapping.CustomName);

            nextBridge.StampFriendlyNames(BmwSnapshot(), deviceName: "Y", reloaded);

            Assert.Equal("Y", nextMapping.CustomName);
        }

        [Fact]
        public void StampFriendlyNames_UserTypedName_IsNeverOverwritten_AndRecordedAsTheUsers()
        {
            var (bridge, mapping) = NewBmwMapping(customName: "My GT3 Rim");
            var settings = new FanatecPluginSettings();

            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "X", settings);
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "Y", settings);

            Assert.Equal("My GT3 Rim", mapping.CustomName);
            Assert.True(settings.GetControlMapperStamp(BmwVariant)!.IsUsers);
        }

        [Fact]
        public void StampFriendlyNames_UserReplacesAStampedName_IsLeftAlone()
        {
            var (bridge, mapping) = NewBmwMapping(customName: null);
            var settings = new FanatecPluginSettings();
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "X", settings);

            mapping.CustomName = "My GT3 Rim";
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "Y", settings);

            Assert.Equal("My GT3 Rim", mapping.CustomName);
        }

        [Fact]
        public void StampFriendlyNames_UserNameSurvivesDeviceNameCollisionUntilCleared()
        {
            var (bridge, mapping) = NewBmwMapping(customName: null);
            var settings = new FanatecPluginSettings();
            var snap = BmwSnapshot();
            bridge.StampFriendlyNames(snap, "X", settings);

            mapping.CustomName = "GT3";
            bridge.StampFriendlyNames(snap, "X", settings);
            Assert.True(settings.GetControlMapperStamp(BmwVariant)!.IsUsers);

            bridge.StampFriendlyNames(snap, "GT3", settings);
            Assert.True(settings.GetControlMapperStamp(BmwVariant)!.IsUsers);
            bridge.StampFriendlyNames(snap, "Y", settings);
            Assert.Equal("GT3", mapping.CustomName);

            mapping.CustomName = "";
            bridge.StampFriendlyNames(snap, "Y", settings);
            Assert.Equal("Y", mapping.CustomName);
        }

        [Fact]
        public void StampFriendlyNames_UserEditAlreadyMatchesNewDeviceName_IsLeftAlone()
        {
            var (bridge, mapping) = NewBmwMapping(customName: null);
            var settings = new FanatecPluginSettings();
            var snap = BmwSnapshot();
            bridge.StampFriendlyNames(snap, "X", settings);

            mapping.CustomName = "GT3";
            bridge.StampFriendlyNames(snap, "GT3", settings);
            bridge.StampFriendlyNames(snap, "Y", settings);

            Assert.Equal("GT3", mapping.CustomName);
        }

        [Fact]
        public void StampFriendlyNames_OldDeviceStamp_WaitsForRegistrationAcrossRestart()
        {
            var (bridge, mapping) = NewBmwMapping(customName: "My Rig BMW");
            var settings = new FanatecPluginSettings();
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: null, settings);
            Assert.Equal("My Rig BMW", mapping.CustomName);
            Assert.False(settings.GetControlMapperStamp(BmwVariant)!.IsUsers);

            var reloaded = Newtonsoft.Json.JsonConvert.DeserializeObject<FanatecPluginSettings>(
                Newtonsoft.Json.JsonConvert.SerializeObject(settings))!;
            var (nextBridge, nextMapping) = NewBmwMapping(mapping.CustomName);
            nextBridge.StampFriendlyNames(BmwSnapshot(), deviceName: null, reloaded);
            nextBridge.StampFriendlyNames(BmwSnapshot(), "My Rig BMW", reloaded);
            Assert.True(reloaded.GetControlMapperStamp(BmwVariant)!.FromDevice);
            nextBridge.StampFriendlyNames(BmwSnapshot(), "Renamed", reloaded);

            Assert.Equal("Renamed", nextMapping.CustomName);
        }

        [Fact]
        public void StampFriendlyNames_NameEditedBeforeRegistration_IsLeftAlone()
        {
            var (bridge, mapping) = NewBmwMapping(customName: "Possible old stamp");
            var settings = new FanatecPluginSettings();
            var snap = BmwSnapshot();
            bridge.StampFriendlyNames(snap, deviceName: null, settings);

            mapping.CustomName = "GT3";
            bridge.StampFriendlyNames(snap, "GT3", settings);
            bridge.StampFriendlyNames(snap, "Y", settings);

            Assert.Equal("GT3", mapping.CustomName);
        }

        [Fact]
        public void StampFriendlyNames_UnknownName_OnlyTheFirstDeviceNameCanClaimIt()
        {
            var (bridge, mapping) = NewBmwMapping(customName: "GT3");
            var settings = new FanatecPluginSettings();
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: null, settings);

            // A new profile default is no evidence of an old device stamp.
            bridge.StampFriendlyNames(BmwSnapshot(shortName: "GT3"), deviceName: null, settings);
            bridge.StampFriendlyNames(BmwSnapshot(), "X", settings);
            Assert.Equal("GT3", mapping.CustomName);
            Assert.True(settings.GetControlMapperStamp(BmwVariant)!.IsUsers);

            bridge.StampFriendlyNames(BmwSnapshot(), "GT3", settings);
            bridge.StampFriendlyNames(BmwSnapshot(), "Y", settings);
            Assert.Equal("GT3", mapping.CustomName);
        }

        [Fact]
        public void StampFriendlyNames_OldDefaultStamp_NothingRecorded_IsRefreshedAndRecorded()
        {
            // A version before the record stamped the profile's short name.
            var (bridge, mapping) = NewBmwMapping(customName: "BMW M4 GT3");
            var settings = new FanatecPluginSettings();

            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "X", settings);

            Assert.Equal("X", mapping.CustomName);
            Assert.Equal("X", settings.GetControlMapperStamp(BmwVariant)!.Name);
        }

        [Fact]
        public void StampFriendlyNames_OldStampOfARenamedDevice_IsAdoptedAndThenFollows()
        {
            // A version before the record stamped the device's name "X"; it still matches.
            var (bridge, mapping) = NewBmwMapping(customName: "X");
            var settings = new FanatecPluginSettings();

            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "X", settings);
            Assert.Equal("X", settings.GetControlMapperStamp(BmwVariant)!.Name);

            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "Y", settings);

            Assert.Equal("Y", mapping.CustomName);
        }

        [Fact]
        public void StampFriendlyNames_OnceRecorded_ADefaultNameTheUserTypedIsLeftAlone()
        {
            var (bridge, mapping) = NewBmwMapping(customName: null);
            var settings = new FanatecPluginSettings();
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "X", settings);

            // Today's default name, but not what was stamped: the user typed it.
            mapping.CustomName = "Podium BMW M4 GT3";
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "Y", settings);

            Assert.Equal("Podium BMW M4 GT3", mapping.CustomName);
        }

        // The device's name is unavailable for a moment while the identity settles
        // and before a device registers; the fallback name must not act on that.

        [Fact]
        public void StampFriendlyNames_DeviceNameBrieflyUnavailable_RenamedDeviceStampIsLeftAlone()
        {
            var (bridge, mapping) = NewBmwMapping(customName: null);
            var settings = new FanatecPluginSettings();
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "My Rig BMW", settings);

            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: null, settings);

            Assert.Equal("My Rig BMW", mapping.CustomName);
            Assert.Equal("My Rig BMW", settings.GetControlMapperStamp(BmwVariant)!.Name);

            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "My Rig BMW 2", settings);
            Assert.Equal("My Rig BMW 2", mapping.CustomName);
        }

        [Fact]
        public void StampFriendlyNames_DeviceNameBrieflyUnavailable_ShortNameTheUserTypedIsNotTakenOver()
        {
            var (bridge, mapping) = NewBmwMapping(customName: null);
            var settings = new FanatecPluginSettings();
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "My Rig BMW", settings);

            // The user prefers the short name here, which is also the fallback name.
            mapping.CustomName = "BMW M4 GT3";
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: null, settings);
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "My Rig BMW", settings);

            Assert.Equal("BMW M4 GT3", mapping.CustomName);
        }

        [Fact]
        public void StampFriendlyNames_DeviceNameUnavailableAtStartup_DefaultNamedDeviceKeepsFollowing()
        {
            var (bridge, mapping) = NewBmwMapping(customName: null);
            var settings = new FanatecPluginSettings();
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "BMW M4 GT3", settings);

            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: null, settings);
            Assert.True(settings.GetControlMapperStamp(BmwVariant)!.FromDevice);

            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "Renamed", settings);
            Assert.Equal("Renamed", mapping.CustomName);
        }

        [Fact]
        public void StampFriendlyNames_DeviceAddedLater_ReplacesTheFallbackStamp()
        {
            var (bridge, mapping) = NewBmwMapping(customName: null);
            var settings = new FanatecPluginSettings();
            bridge.StampFriendlyNames(BmwSnapshot(shortName: "Old short name"), deviceName: null, settings);
            Assert.Equal("Old short name", mapping.CustomName);

            // The stamp is no longer one of today's default names, so only the record
            // can say it is ours.
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "My Rig BMW", settings);

            Assert.Equal("My Rig BMW", mapping.CustomName);
        }

        [Fact]
        public void StampFriendlyNames_UserTookOver_AnEarlierStampTypedLaterIsLeftAlone()
        {
            var (bridge, mapping) = NewBmwMapping(customName: null);
            var settings = new FanatecPluginSettings();
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "X", settings);

            mapping.CustomName = "User Custom";
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "Y", settings);
            mapping.CustomName = "X";
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "Y", settings);

            Assert.Equal("X", mapping.CustomName);
        }

        [Fact]
        public void StampFriendlyNames_UserClearsTheirName_IsStampedAgain()
        {
            var (bridge, mapping) = NewBmwMapping(customName: "My GT3 Rim");
            var settings = new FanatecPluginSettings();
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "X", settings);

            mapping.CustomName = "";
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "X", settings);
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "Y", settings);

            Assert.Equal("Y", mapping.CustomName);
        }

        [Theory]
        [InlineData(false, "My GT3 Rim")]
        [InlineData(true, "My GT3 Rim")]
        [InlineData(false, null)]
        [InlineData(true, null)]
        public void StampFriendlyNames_LateRegistration_RecognisesLegacyStampInEitherOrder(
            bool legacyFirst, string? otherName)
        {
            var (bridge, pm, _, _) = NewSetup();
            Assert.True(bridge.EnsureRegistered(pm));
            var maps = ((IFakeControlMapper)pm.Plugin!).Settings.ControllerMappings;
            var legacy = new FakeControllerDescription
            {
                VendorID = FanaBridgeVariantProvider.FanatecVendorId, ProductId = 0x0020,
                Variant = BmwVariant, CustomName = "Old device name",
            };
            var other = AddBmwMapping(legacy, otherName);
            maps.Add(new FakeControllerSourceMapping { ControllerDescription = legacyFirst ? legacy : other });
            maps.Add(new FakeControllerSourceMapping { ControllerDescription = legacyFirst ? other : legacy });
            var settings = new FanatecPluginSettings();
            var snap = BmwSnapshot();

            bridge.StampFriendlyNames(snap, deviceName: null, settings);
            var pending = settings.GetControlMapperStamp(BmwVariant);
            bridge.StampFriendlyNames(snap, deviceName: null, settings);
            Assert.Same(pending, settings.GetControlMapperStamp(BmwVariant));
            // A newly stamped fallback can disappear before registration.
            if (otherName == null)
                maps.RemoveAt(legacyFirst ? 1 : 0);
            bridge.StampFriendlyNames(snap, "Old device name", settings);
            bridge.StampFriendlyNames(snap, "New device name", settings);

            Assert.Equal("New device name", legacy.CustomName);
            if (otherName != null)
                Assert.Equal(otherName, other.CustomName);
        }

        [Fact]
        public void StampFriendlyNames_TwoMappings_OnlyTheStampedOneFollows()
        {
            var (bridge, pm, _, _) = NewSetup();
            Assert.True(bridge.EnsureRegistered(pm));
            var cm = (IFakeControlMapper)pm.Plugin!;
            var ours = new FakeControllerDescription
            {
                VendorID = FanaBridgeVariantProvider.FanatecVendorId, ProductId = 0x0020, Variant = BmwVariant,
            };
            var theirs = AddBmwMapping(ours, customName: "My GT3 Rim");
            cm.Settings.ControllerMappings.Add(new FakeControllerSourceMapping { ControllerDescription = ours });
            cm.Settings.ControllerMappings.Add(new FakeControllerSourceMapping { ControllerDescription = theirs });
            var settings = new FanatecPluginSettings();

            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "X", settings);
            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "Y", settings);

            Assert.Equal("Y", ours.CustomName);
            Assert.Equal("My GT3 Rim", theirs.CustomName);
        }

        [Fact]
        public void StampFriendlyNames_NoSettings_StillStampsAnUnnamedMapping()
        {
            var (bridge, mapping) = NewBmwMapping(customName: null);

            bridge.StampFriendlyNames(BmwSnapshot(), deviceName: "X", settings: null);

            Assert.Equal("X", mapping.CustomName);
        }

        [Fact]
        public void DescribeResolution_UsesSuppliedSnapshotForHeaderPidAndProvider()
        {
            var (bridge, pm, _, _) = NewSetup();
            Assert.True(bridge.EnsureRegistered(pm));

            var snap = new WheelbaseSnapshot(
                connected: true, productId: 0x0020, productName: "ClubSport DD+", wheelChangeCount: 1,
                identityStable: true, baseType: 0x0C, baseCode: "CSDDPlus",
                wheelDetected: true, wheelCode: "PHUB", wheelWireCode: 0x0B,
                isHub: true, moduleCode: "PBMR", moduleWireCode: 0x02,
                isSrmConverter: false, srmKitFirmware: null, capabilities: WheelCapabilities.None);

            string report = bridge.DescribeResolution(pm, snap);

            Assert.Contains("FS_WHEEL_SWTYPE_PHUB_PBMR", report);
            Assert.Contains("Podium Hub + Button Module Rally", report);
            Assert.Contains("Live wheel PID: 0x0020", report);
            Assert.Contains("FanaBridgeVariantProvider => FS_WHEEL_SWTYPE_PHUB_PBMR", report);
        }
    }
}
