using System;
using System.IO;
using System.Linq;
using FanaBridge.Lab.Scenarios;
using Xunit;

namespace FanaBridge.Tests.Lab.Scenarios
{
    public class ScenarioTests
    {
        private static Scenario Parse(string steps, string mode = "standalone", string templates = "{}") =>
            Scenario.Parse("{\"id\":\"t\",\"title\":\"T\",\"mode\":\"" + mode + "\",\"templates\":" + templates + ",\"steps\":" + steps + "}");

        private static ScenarioException Fails(string steps, string mode = "standalone", string templates = "{}") =>
            Assert.Throws<ScenarioException>(() => Parse(steps, mode, templates));

        [Fact]
        public void Parses_every_step_type_and_numbers_steps_without_ids()
        {
            var s = Parse(@"[
                {""type"":""instruct"",""text"":""Pull the rim""},
                {""type"":""observe"",""id"":""look"",""questions"":[{""id"":""rev"",""prompt"":""Rev?"",""answers"":[""Dark"",""Lit""]}]},
                {""type"":""set"",""output"":""revLeds"",""color"":""#FF0000"",""count"":9},
                {""type"":""blank"",""output"":""all""},
                {""type"":""wait"",""ms"":100},
                {""type"":""readIdentity"",""expect"":{""wheel"":""PSWBMW""}},
                {""type"":""software"",""action"":""usbRestart""}
            ]");
            Assert.Equal(7, s.Steps.Count);
            Assert.Equal("01-instruct", s.Steps[0].Id);
            Assert.Equal("look", s.Steps[1].Id);
            Assert.True(s.Steps[0].IsHuman);
            Assert.False(s.Steps[2].IsHuman);
            Assert.Equal(new[] { "Dark", "Lit", Question.Other }, s.Steps[1].Questions[0].AllAnswers);
            Assert.Equal("PSWBMW", s.Steps[5].Expect!.Wheel);
        }

        // ── Which wheel bases a scenario is for ──────────────────────────

        private static Scenario For(string wheelbases) =>
            Scenario.Parse("{\"id\":\"t\",\"title\":\"T\",\"mode\":\"standalone\",\"wheelbases\":" + wheelbases +
                           ",\"steps\":[{\"type\":\"instruct\",\"text\":\"Go\"}]}");

        [Fact]
        public void A_scenario_can_name_the_wheel_bases_it_is_for()
        {
            var s = For("[\"PDD1\",\"PDD1_PS4\",\"PDD2\"]");

            Assert.Equal(new[] { "PDD1", "PDD1_PS4", "PDD2" }, s.Wheelbases);
            Assert.True(s.IsFor("PDD2"));
            Assert.False(s.IsFor("CSDDPlus"));
            Assert.False(s.IsFor(null));   // a base that has not said what it is
            Assert.Equal("a Podium DD1, Podium DD1 (PS4) or Podium DD2", s.DescribeWheelbases());
            Assert.Equal("a ClubSport DD+", For("[\"CSDDPlus\"]").DescribeWheelbases());
        }

        [Fact]
        public void A_scenario_that_names_none_is_for_any_base()
        {
            var s = Parse(@"[{""type"":""instruct"",""text"":""Go""}]");

            Assert.Null(s.Wheelbases);
            Assert.True(s.IsFor("CSDDPlus"));
            Assert.True(s.IsFor(null));
            Assert.Null(s.DescribeWheelbases());
        }

        [Fact]
        public void The_wheel_bases_a_scenario_names_are_checked_like_the_rest_of_it()
        {
            var unknown = Assert.Throws<ScenarioException>(() => For("[\"PDD1\",\"Podium DD2\"]"));
            Assert.Contains(unknown.Errors, e => e.Contains("'Podium DD2' is not a wheel base code") && e.Contains("PDD2"));

            var empty = Assert.Throws<ScenarioException>(() => For("[]"));
            Assert.Contains(empty.Errors, e => e.Contains("at least one wheel base"));

            var twice = Assert.Throws<ScenarioException>(() => For("[\"PDD1\",\"PDD1\"]"));
            Assert.Contains(twice.Errors, e => e.Contains("more than once"));

            // Codes are the identity layer's, letter for letter.
            Assert.Throws<ScenarioException>(() => For("[\"pdd1\"]"));
        }

        [Fact]
        public void Templates_expand_with_a_prefix_and_substituted_text()
        {
            var s = Parse(@"[
                {""type"":""use"",""template"":""look"",""prefix"":""a"",""with"":{""when"":""after the reseat""}},
                {""type"":""use"",""template"":""look"",""prefix"":""b"",""with"":{""when"":""after the swap""}}
            ]", templates: @"{""look"":[
                {""type"":""instruct"",""id"":""i"",""text"":""Look {{when}}.""},
                {""type"":""use"",""template"":""inner"",""prefix"":""in""}
            ], ""inner"":[ {""type"":""wait"",""id"":""w"",""ms"":1,""detail"":""{{when}}""} ]}");

            Assert.Equal(new[] { "a.i", "a.in.w", "b.i", "b.in.w" }, s.Steps.Select(x => x.Id).ToArray());
            Assert.Equal("Look after the reseat.", s.Steps[0].Text);
            Assert.Equal("after the swap", s.Steps[3].Detail);
        }

        // A template that calls another can pass on its own values. The inner
        // template sees them filled in, not as "{{n}}".
        [Fact]
        public void A_template_passes_its_own_values_on_to_a_template_it_uses()
        {
            var s = Parse(@"[
                {""type"":""use"",""template"":""value"",""prefix"":""v1"",""with"":{""n"":""1"",""itm"":""off""}},
                {""type"":""use"",""template"":""value"",""prefix"":""v2"",""with"":{""n"":""2"",""itm"":""on""}}
            ]", templates: @"{""value"":[
                {""type"":""use"",""template"":""look"",""prefix"":""seen"",""with"":{""what"":""value {{n}}, with ITM {{itm}}""}}
            ], ""look"":[ {""type"":""instruct"",""id"":""i"",""text"":""Sent {{what}}.""} ]}");

            Assert.Equal(new[] { "v1.seen.i", "v2.seen.i" }, s.Steps.Select(x => x.Id).ToArray());
            Assert.Equal("Sent value 1, with ITM off.", s.Steps[0].Text);
            Assert.Equal("Sent value 2, with ITM on.", s.Steps[1].Text);
        }

        // A placeholder nothing fills in would reach the person as "{{n}}".
        [Fact]
        public void A_placeholder_no_template_call_fills_in_is_an_error()
        {
            var ex = Fails(@"[
                {""type"":""use"",""template"":""look"",""with"":{""when"":""now""}},
                {""type"":""instruct"",""id"":""top"",""text"":""Look {{where}}.""}
            ]", templates: @"{""look"":[ {""type"":""instruct"",""id"":""i"",""text"":""Look {{when}} at {{what}}.""} ]}");

            Assert.Contains(ex.Errors, e => e.Contains("Step 1") && e.Contains("{{what}} is never given a value"));
            Assert.Contains(ex.Errors, e => e.Contains("Step 2") && e.Contains("{{where}} is never given a value"));
            Assert.DoesNotContain(ex.Errors, e => e.Contains("{{when}}"));
        }

        [Fact]
        public void Only_an_instruct_step_can_be_one_the_scenario_stops_at()
        {
            var s = Parse(@"[{""type"":""instruct"",""id"":""end"",""text"":""Not for this wheel"",""stop"":true},
                             {""type"":""instruct"",""id"":""on"",""text"":""Go on""}]");
            Assert.True(s.Steps[0].Stop);
            Assert.False(s.Steps[1].Stop);

            var ex = Fails(@"[
                {""type"":""observe"",""id"":""o"",""stop"":true,""questions"":[{""id"":""q"",""prompt"":""?"",""answers"":[""Dark"",""Lit""]}]},
                {""type"":""wait"",""id"":""w"",""ms"":1,""stop"":true}
            ]");
            Assert.Equal(2, ex.Errors.Count);
            Assert.All(ex.Errors, e => Assert.Contains("stop applies to instruct steps only", e));
        }

        [Fact]
        public void Reports_every_problem_at_once()
        {
            var ex = Fails(@"[
                {""type"":""instruct"",""id"":""x""},
                {""type"":""instruct"",""id"":""x"",""text"":""t""},
                {""type"":""set"",""output"":""revLeds"",""color"":""red""},
                {""type"":""use"",""template"":""nope""},
                {""type"":""observe"",""questions"":[{""id"":""q"",""prompt"":""?"",""answers"":[""Only""],""allowOther"":false}]}
            ]");
            Assert.Contains(ex.Errors, e => e.Contains("instruct needs text"));
            Assert.Contains(ex.Errors, e => e.Contains("duplicate id"));
            Assert.Contains(ex.Errors, e => e.Contains("not a #RRGGBB"));
            Assert.Contains(ex.Errors, e => e.Contains("Unknown template 'nope'"));
            Assert.Contains(ex.Errors, e => e.Contains("at least two answers"));
        }

        [Fact]
        public void SimHub_mode_refuses_steps_that_drive_the_hardware()
        {
            var ex = Fails(@"[
                {""type"":""set"",""output"":""display"",""text"":""t1""},
                {""type"":""readIdentity""},
                {""type"":""software"",""action"":""labDisconnect""}
            ]", mode: "simHub");
            Assert.Equal(3, ex.Errors.Count);
            Assert.Contains(ex.Errors, e => e.Contains("needs standalone mode"));
            Assert.Contains(ex.Errors, e => e.Contains("action must be one of"));
        }

        [Fact]
        public void Standalone_mode_refuses_SimHub_actions()
        {
            var ex = Fails(@"[{""type"":""software"",""action"":""startSimHub""}]");
            Assert.Contains(ex.Errors, e => e.Contains("action must be one of"));
        }

        [Fact]
        public void Conditions_must_name_an_earlier_answer()
        {
            var ex = Fails(@"[
                {""type"":""instruct"",""text"":""t"",""when"":{""answer"":""later.q"",""is"":""Yes""}},
                {""type"":""observe"",""id"":""later"",""questions"":[{""id"":""q"",""prompt"":""?"",""answers"":[""Yes"",""No""]}]},
                {""type"":""instruct"",""text"":""t"",""when"":{""answer"":""later.q"",""is"":""Maybe""}},
                {""type"":""instruct"",""text"":""t"",""when"":{""answer"":""later.q""}}
            ]");
            Assert.Contains(ex.Errors, e => e.Contains("must name an earlier step.question"));
            Assert.Contains(ex.Errors, e => e.Contains("'Maybe', which is not one of its answers"));
            Assert.Contains(ex.Errors, e => e.Contains("exactly one of is or not"));
        }

        [Fact]
        public void Unknown_fields_are_errors_not_silently_ignored()
        {
            var ex = Fails(@"[{""type"":""wait"",""ms"":1,""milliseconds"":5}]");
            Assert.Contains(ex.Errors, e => e.Contains("milliseconds"));
        }

        [Fact]
        public void Every_bundled_scenario_is_valid()
        {
            string dir = Path.Combine(RepoRoot(), "tools", "FanaBridge.HardwareLab", "Scenarios");
            var files = Directory.GetFiles(dir, "*.json");
            Assert.NotEmpty(files);
            foreach (var f in files)
            {
                var s = Scenario.Load(f);
                Assert.True(s.EstimatedMinutes > 0, f + " has no time estimate");
            }
        }

        internal static string RepoRoot()
        {
            string? dir = AppDomain.CurrentDomain.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "FanaBridge.sln")))
                dir = Path.GetDirectoryName(dir);
            return dir ?? throw new InvalidOperationException("Repository root not found.");
        }
    }
}
