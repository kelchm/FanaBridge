using System;
using System.Linq;
using System.Threading;
using FanaBridge.Core.Tracing;
using FanaBridge.HardwareTest;
using FanaBridge.Tests.Core.Tracing;
using Xunit;

namespace FanaBridge.Tests.Plugin.HardwareTest
{
    /// <summary>
    /// The transport FanaBridge's own output goes through. Paused, it lets
    /// nothing reach the base, and pausing it waits for what was already on
    /// its way.
    /// </summary>
    public class PausableTransportTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

        private static byte[] Col03(byte b2) => new byte[64].With(0xFF, 0x01, b2);
        private static byte[] Col01(byte b4) => new byte[8].With(0x01, 0xF8, 0x09, 0x01, b4);

        [Fact]
        public void While_paused_no_send_reaches_the_base_and_each_is_reported_as_not_sent()
        {
            var wire = new WireLog();
            var output = new PausableTransport(wire);
            Assert.True(output.SendCol03(Col03(1)));

            output.Pause();
            Assert.True(output.IsPaused);
            Assert.False(output.SendCol03(Col03(2)));
            Assert.False(output.SendCol01(Col01(2)));
            using (output.BeginBatch())
                Assert.False(output.SendCol03(Col03(3)));

            Assert.Single(wire.Sent());
            Assert.Equal(3, output.Refused);
            // A paused batch takes nothing from the wheelbase's transport, which the test is sending on.
            Assert.Equal(0, wire.Batches);

            output.Resume();
            Assert.True(output.SendCol01(Col01(4)));
            Assert.Equal(2, wire.Count);
        }

        [Fact]
        public void While_paused_the_replies_on_the_wire_are_not_this_transports_to_read()
        {
            var wire = new WireLog();
            var output = new PausableTransport(wire);
            wire.Itm.Enqueue(new byte[64].With(0xFF, 0x05));

            output.Pause();
            Assert.Equal(-1, output.ItmReports.TryRead(new byte[64], 0));
            output.ItmReports.Flush();
            Assert.Equal(1, wire.Itm.PendingCount);

            output.Resume();
            Assert.Equal(64, output.ItmReports.TryRead(new byte[64], 0));
        }

        [Fact]
        public void Pausing_waits_for_a_batch_that_is_already_in_progress()
        {
            var wire = new WireLog();
            var output = new PausableTransport(wire);
            using (var inBatch = new ManualResetEventSlim())
            using (var finish = new ManualResetEventSlim())
            using (var paused = new ManualResetEventSlim())
            {
                var writer = new Thread(() =>
                {
                    using (output.BeginBatch())
                    {
                        output.SendCol03(Col03(1));
                        inBatch.Set();
                        finish.Wait(Wait);
                        output.SendCol03(Col03(2));   // still part of the batch that began before the pause
                    }
                });
                writer.Start();
                Assert.True(inBatch.Wait(Wait));

                var pauser = new Thread(() => { output.Pause(); paused.Set(); });
                pauser.Start();
                Assert.False(paused.Wait(200), "the pause returned while a batch was still sending");

                finish.Set();
                Assert.True(paused.Wait(Wait));
                writer.Join();
                pauser.Join();

                Assert.Equal(2, wire.Count);
                Assert.False(output.SendCol03(Col03(3)));
                Assert.Equal(2, wire.Count);
            }
        }

        [Fact]
        public void A_refused_send_is_in_the_hid_trace_with_the_reason()
        {
            HidTrace.ResetForTest();
            var writer = new TraceSessionTests.GatedWriter(open: true);
            var session = new TraceSession("test", () => writer);
            try
            {
                HidTrace.Install(session);
                var output = new PausableTransport(new WireLog());
                output.Pause();
                output.SendCol01(Col01(2));
            }
            finally
            {
                HidTrace.Install(null);
                Assert.True(session.Close(Wait));
                HidTrace.ResetForTest();
            }

            var line = TraceSessionTests.Lines(writer.Text).Single(l => (string?)l["kind"] == "out");
            Assert.Equal("col01", (string?)line["ch"]);
            Assert.Equal("refused", (string?)line["result"]);
            Assert.Equal(PausableTransport.RefusedReason, (string?)line["error"]);
            // The bytes that say which command it was, and none of what it carried:
            // a refused frame can hold what a game or a person put on a display.
            Assert.Equal("01F809", (string?)line["hex"]);
        }

        [Fact]
        public void One_thread_can_be_let_through_the_pause_and_only_that_thread()
        {
            var wire = new WireLog();
            var output = new PausableTransport(wire);
            output.Pause();

            bool other = true;
            using (output.LetThisThreadThrough())
            {
                Assert.True(output.SendCol03(Col03(1)));
                using (output.BeginBatch())
                    Assert.True(output.SendCol01(Col01(2)));
                var thread = new Thread(() => other = output.SendCol03(Col03(3)));
                thread.Start();
                thread.Join();
                // Only one thread at a time, so nobody else's send can ride along.
                Assert.Throws<InvalidOperationException>(() => output.LetThisThreadThrough());
            }

            Assert.False(other);
            Assert.Equal(2, wire.Count);
            Assert.Equal(1, wire.Batches);
            // The pass is over: this thread is refused again.
            Assert.False(output.SendCol03(Col03(4)));
            Assert.Equal(2, wire.Count);
        }
    }

    internal static class ByteArrayExtensions
    {
        /// <summary>Sets the first bytes of an array and returns it.</summary>
        public static byte[] With(this byte[] array, params byte[] head)
        {
            Array.Copy(head, array, head.Length);
            return array;
        }
    }
}
