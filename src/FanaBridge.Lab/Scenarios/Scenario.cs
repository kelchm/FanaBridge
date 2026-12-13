using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FanaBridge.Lab.Scenarios
{
    /// <summary>Where a scenario's output comes from.</summary>
    public enum ScenarioMode
    {
        /// <summary>SimHub is closed; the lab opens the base and drives outputs itself.</summary>
        Standalone,

        /// <summary>SimHub runs FanaBridge with the trace on; the lab records only step events.</summary>
        SimHub,
    }

    public enum StepType
    {
        Instruct,
        Observe,
        Set,
        Blank,
        Wait,
        ReadIdentity,
        Software,
    }

    /// <summary>
    /// Makes a step or a question depend on an earlier answer:
    /// <c>{"answer": "base.leds", "is": "Yes"}</c> or <c>{"answer": "base.leds", "not": "Yes"}</c>,
    /// where <c>answer</c> is "stepId.questionId".
    /// </summary>
    public sealed class Condition
    {
        public string Answer { get; set; } = "";
        public string? Is { get; set; }
        public string? Not { get; set; }

        public string StepId => Answer.Contains('.') ? Answer.Substring(0, Answer.LastIndexOf('.')) : Answer;
        public string QuestionId => Answer.Contains('.') ? Answer.Substring(Answer.LastIndexOf('.') + 1) : "";
    }

    /// <summary>One question on an observe step.</summary>
    public sealed class Question
    {
        public string Id { get; set; } = "";
        public Condition? When { get; set; }
        public string Prompt { get; set; } = "";
        public List<string> Answers { get; set; } = new List<string>();

        /// <summary>Adds "Something else" as the last answer, which asks for a note.</summary>
        public bool AllowOther { get; set; } = true;

        public const string Other = "Something else";

        public IReadOnlyList<string> AllAnswers =>
            AllowOther && !Answers.Contains(Other) ? Answers.Concat(new[] { Other }).ToList() : Answers;
    }

    /// <summary>What a readIdentity step expects to find attached.</summary>
    public sealed class IdentityExpectation
    {
        /// <summary>Wheel or hub code (PSWBMW, PHUB), "none" for nothing attached, or null for any.</summary>
        public string? Wheel { get; set; }

        /// <summary>Module code (PBME, PBMR), "none", or null for any.</summary>
        public string? Module { get; set; }

        public override string ToString() =>
            (Wheel ?? "any") + (Module == null ? "" : " + " + Module);
    }

    /// <summary>
    /// One step. A single shape for every type keeps the data files flat; the
    /// fields that apply depend on <see cref="Type"/> and are checked by
    /// <see cref="Scenario.Validate"/>.
    /// </summary>
    public sealed class Step
    {
        public StepType Type { get; set; }
        public string Id { get; set; } = "";

        /// <summary>Short label for the header, the log and the diff.</summary>
        public string? Title { get; set; }

        /// <summary>The instruction, observation heading or progress text.</summary>
        public string? Text { get; set; }

        /// <summary>Smaller supporting text under <see cref="Text"/>.</summary>
        public string? Detail { get; set; }

        /// <summary>Runs the step only when an earlier answer matches.</summary>
        public Condition? When { get; set; }

        /// <summary>
        /// Compare this step's timing in the diff. Only for automated steps
        /// whose own start triggers the traffic; never for a step a person,
        /// a USB event or a polling delay can shift.
        /// </summary>
        public bool? Timed { get; set; }

        /// <summary>How the diff compares the step: exact (default), presence or ignore.</summary>
        public string? Compare { get; set; }

        /// <summary>
        /// Steps sharing a group are compared as one segment, so it does not
        /// matter when, within it, the person pressed Done.
        /// </summary>
        public string? Group { get; set; }

        /// <summary>A raw report may write a persistent setting only when this is true.</summary>
        public bool? AllowPersistent { get; set; }

        // instruct
        /// <summary>The scenario ends here: the step has no Done, only Back and stopping the session.</summary>
        public bool Stop { get; set; }

        // observe
        public List<Question> Questions { get; set; } = new List<Question>();

        // set / blank
        public string? Output { get; set; }
        public List<string>? Colors { get; set; }
        public string? Color { get; set; }
        public int? Count { get; set; }
        public List<int>? Intensities { get; set; }
        public int? Intensity { get; set; }
        public string? ColorFormat { get; set; }
        public List<bool>? Leds { get; set; }
        public string? Ch { get; set; }
        public string? Hex { get; set; }
        public int? Page { get; set; }
        public Dictionary<string, JToken>? Values { get; set; }
        public bool? Host { get; set; }

        // wait
        public int? Ms { get; set; }

        // readIdentity
        public int? TimeoutMs { get; set; }
        public IdentityExpectation? Expect { get; set; }

        // software
        public string? Action { get; set; }

        /// <summary>Steps paced by the person at the rig; their timing is not compared.</summary>
        [JsonIgnore]
        public bool IsHuman => Type == StepType.Instruct || Type == StepType.Observe;

        [JsonIgnore]
        public string Label => Title ?? Text ?? Output ?? Action ?? Type.ToString();
    }

    /// <summary>A scenario: an ordered list of steps loaded from a JSON data file.</summary>
    public sealed class Scenario
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string? Description { get; set; }
        public ScenarioMode Mode { get; set; }
        public int? EstimatedMinutes { get; set; }

        /// <summary>
        /// The wheelbases the scenario is for, by the codes the identity
        /// layer gives them (<c>PDD1</c>, <c>PDD2</c>, <c>CSDDPlus</c> …), or
        /// null when it is for any base. A scenario that only makes sense on
        /// some bases, or that changes a setting a base keeps, names them
        /// here. What a host does about another base is the host's: one that
        /// runs on other people's hardware refuses, and the developer's shows
        /// the requirement and runs.
        /// </summary>
        public List<string>? Wheelbases { get; set; }

        public List<Step> Steps { get; set; } = new List<Step>();

        /// <summary>Whether the scenario is for a base with this code. A scenario that names no bases is for every one.</summary>
        public bool IsFor(string? baseCode) =>
            Wheelbases == null || (baseCode != null && Wheelbases.Contains(baseCode));

        /// <summary>
        /// The bases the scenario is for, by the names people know them by:
        /// "a Podium DD1, Podium DD1 (PS4), or Podium DD2". Null when it is for any.
        /// </summary>
        public string? DescribeWheelbases()
        {
            if (Wheelbases == null || Wheelbases.Count == 0) return null;
            var names = Wheelbases.Select(code => Core.Devices.Identity.FanatecIdentity.FriendlyBase(code) ?? code).ToList();
            string list = names.Count == 1
                ? names[0]
                : names.Count == 2
                    ? names[0] + " or " + names[1]
                    : string.Join(", ", names.Take(names.Count - 1)) + ", or " + names[names.Count - 1];
            return "a " + list;
        }

        /// <summary>The file it was loaded from, if any.</summary>
        [JsonIgnore]
        public string? SourcePath { get; set; }

        /// <summary>
        /// The JSON it was parsed from. A scenario that came from text, not a
        /// file, is saved into the session folder from this.
        /// </summary>
        [JsonIgnore]
        public string? SourceText { get; private set; }

        // The names validation accepts. Read-only, so no caller can change
        // what every later scenario is checked against.
        public static IReadOnlyList<string> SetOutputs { get; } = Array.AsReadOnly(new[]
            { "revLeds", "flagLeds", "buttonLeds", "legacyRev", "baseRev", "display", "displayOwnership", "itm", "raw", "buttonAnimation" });

        public static IReadOnlyList<string> BlankOutputs { get; } = Array.AsReadOnly(new[]
            { "revLeds", "flagLeds", "buttonLeds", "legacyRev", "baseRev", "display", "itm", "all" });

        public static IReadOnlyList<string> StandaloneActions { get; } = Array.AsReadOnly(new[]
            { "usbRestart", "usbDisable", "usbEnable", "labDisconnect", "labReconnect" });

        public static IReadOnlyList<string> SimHubActions { get; } = Array.AsReadOnly(new[]
            { "usbRestart", "usbDisable", "usbEnable", "startSimHub", "stopSimHub", "restartSimHub" });

        private const int MaxTemplateDepth = 5;

        private static readonly JsonSerializer Serializer = JsonSerializer.Create(new JsonSerializerSettings
        {
            MissingMemberHandling = MissingMemberHandling.Error,
            Converters = { new Newtonsoft.Json.Converters.StringEnumConverter(new Newtonsoft.Json.Serialization.CamelCaseNamingStrategy(), allowIntegerValues: false) },
            DateParseHandling = DateParseHandling.None,
        });

        public static Scenario Load(string path)
        {
            var scenario = Parse(File.ReadAllText(path));
            scenario.SourcePath = path;
            return scenario;
        }

        /// <summary>
        /// Parses a scenario and expands its templates. Throws
        /// <see cref="ScenarioException"/> with every problem found.
        /// </summary>
        public static Scenario Parse(string json)
        {
            JObject root;
            try
            {
                using (var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None })
                    root = JObject.Load(reader);
            }
            catch (JsonException ex)
            {
                throw new ScenarioException(new[] { "Not valid JSON: " + ex.Message });
            }

            var templates = root["templates"] as JObject ?? new JObject();
            root.Remove("templates");
            var stepsToken = root["steps"] as JArray ?? new JArray();
            root.Remove("steps");

            var errors = new List<string>();
            var expanded = new JArray();
            Expand(stepsToken, templates, "", null, expanded, errors, 0);
            for (int i = 0; i < expanded.Count; i++)
                foreach (var name in Unfilled(expanded[i]))
                    errors.Add("Step " + (i + 1) + ": {{" + name + "}} is never given a value.");

            Scenario scenario;
            try
            {
                scenario = root.ToObject<Scenario>(Serializer)!;
            }
            catch (JsonException ex)
            {
                throw new ScenarioException(new[] { "Scenario: " + ex.Message });
            }

            for (int i = 0; i < expanded.Count; i++)
            {
                try
                {
                    var step = expanded[i].ToObject<Step>(Serializer)!;
                    if (string.IsNullOrEmpty(step.Id))
                        step.Id = (i + 1).ToString("D2") + "-" + step.Type.ToString().ToLowerInvariant();
                    scenario.Steps.Add(step);
                }
                catch (JsonException ex)
                {
                    errors.Add("Step " + (i + 1) + ": " + ex.Message);
                }
            }

            errors.AddRange(scenario.Validate());
            if (errors.Count > 0) throw new ScenarioException(errors);
            scenario.SourceText = json;
            return scenario;
        }

        // A step {"type":"use","template":"name","prefix":"p","with":{"k":"v"}} is
        // replaced by the template's steps: ids get "p." in front, and every
        // "{{k}}" in their strings becomes "v". Templates may use templates, and
        // a "with" inside one may pass on its own values: "{{k}}" there is
        // filled in from the template's values before the inner one is expanded.
        private static void Expand(JArray steps, JObject templates, string prefix,
            IReadOnlyDictionary<string, string>? vars, JArray into, List<string> errors, int depth)
        {
            foreach (var token in steps)
            {
                if (!(token is JObject step))
                {
                    errors.Add("Every step must be an object.");
                    continue;
                }
                var copy = (JObject)Substitute(step.DeepClone(), vars);
                if ((string?)copy["type"] != "use")
                {
                    var id = (string?)copy["id"];
                    if (!string.IsNullOrEmpty(id) && prefix.Length > 0) copy["id"] = prefix + id;
                    into.Add(copy);
                    continue;
                }

                string name = (string?)copy["template"] ?? "";
                if (depth >= MaxTemplateDepth)
                {
                    errors.Add("Template '" + name + "' nests too deeply.");
                    continue;
                }
                if (!(templates[name] is JArray body))
                {
                    errors.Add("Unknown template '" + name + "'.");
                    continue;
                }

                var merged = new Dictionary<string, string>();
                if (vars != null) foreach (var kv in vars) merged[kv.Key] = kv.Value;
                if (copy["with"] is JObject with)
                    foreach (var p in with.Properties()) merged[p.Name] = (string?)p.Value ?? "";

                string inner = (string?)copy["prefix"] ?? "";
                Expand(body, templates, prefix + (inner.Length > 0 ? inner + "." : ""), merged, into, errors, depth + 1);
            }
        }

        private static JToken Substitute(JToken token, IReadOnlyDictionary<string, string>? vars)
        {
            if (vars == null || vars.Count == 0) return token;
            switch (token)
            {
                case JValue v when v.Type == JTokenType.String:
                    string s = (string)v!;
                    foreach (var kv in vars) s = s.Replace("{{" + kv.Key + "}}", kv.Value);
                    return new JValue(s);
                case JObject o:
                    foreach (var p in o.Properties().ToList())
                        p.Value = Substitute(p.Value, vars);
                    return o;
                case JArray a:
                    for (int i = 0; i < a.Count; i++) a[i] = Substitute(a[i], vars);
                    return a;
                default:
                    return token;
            }
        }

        // The names of the "{{name}}" placeholders left in a step's strings once
        // its templates are expanded: values no template call gave.
        private static IEnumerable<string> Unfilled(JToken token)
        {
            switch (token)
            {
                case JValue v when v.Type == JTokenType.String:
                    string s = (string)v!;
                    int at = 0;
                    while ((at = s.IndexOf("{{", at, StringComparison.Ordinal)) >= 0)
                    {
                        int end = s.IndexOf("}}", at + 2, StringComparison.Ordinal);
                        if (end < 0) yield break;
                        yield return s.Substring(at + 2, end - at - 2);
                        at = end + 2;
                    }
                    break;
                case JObject o:
                    foreach (var p in o.Properties())
                        foreach (var name in Unfilled(p.Value)) yield return name;
                    break;
                case JArray a:
                    foreach (var item in a)
                        foreach (var name in Unfilled(item)) yield return name;
                    break;
            }
        }

        /// <summary>Every problem with the scenario, or none.</summary>
        public List<string> Validate()
        {
            var errors = new List<string>();
            if (string.IsNullOrWhiteSpace(Id)) errors.Add("The scenario needs an id.");
            if (string.IsNullOrWhiteSpace(Title)) errors.Add("The scenario needs a title.");
            if (Steps.Count == 0) errors.Add("The scenario has no steps.");
            if (Wheelbases != null)
            {
                var known = Core.Devices.Identity.FanatecIdentity.KnownBaseCodes;
                if (Wheelbases.Count == 0)
                    errors.Add("wheelbases must name at least one wheelbase; leave it out for a scenario that is for any.");
                foreach (string code in Wheelbases.Where(c => !known.Contains(c)).Distinct())
                    errors.Add("wheelbases: '" + code + "' is not a wheelbase code. The codes are " + string.Join(", ", known) + ".");
                if (Wheelbases.Distinct().Count() != Wheelbases.Count)
                    errors.Add("wheelbases names a wheelbase more than once.");
            }

            var seen = new HashSet<string>();
            for (int i = 0; i < Steps.Count; i++)
            {
                var s = Steps[i];
                string where = "Step " + (i + 1) + " (" + s.Id + "): ";
                if (!seen.Add(s.Id)) errors.Add(where + "duplicate id; the diff pairs steps by id.");
                CheckCondition(s.When, i, where, errors);
                foreach (var q in s.Questions) CheckCondition(q.When, i, where, errors);
                if (s.Timed == true && s.IsHuman)
                    errors.Add(where + "timed applies to automated steps only; a person sets a human step's pace.");
                if (s.Compare != null && s.Compare != "exact" && s.Compare != "presence" && s.Compare != "ignore")
                    errors.Add(where + "compare must be exact, presence or ignore.");
                if (s.Group != null && i > 0 && Steps[i - 1].Group != s.Group && Steps.Take(i - 1).Any(x => x.Group == s.Group))
                    errors.Add(where + "the steps of group '" + s.Group + "' must be consecutive.");
                if (s.Stop && s.Type != StepType.Instruct)
                    errors.Add(where + "stop applies to instruct steps only.");
                if (s.AllowPersistent != null && s.Output != "raw")
                    errors.Add(where + "allowPersistent applies to raw reports only.");

                switch (s.Type)
                {
                    case StepType.Instruct:
                        if (string.IsNullOrWhiteSpace(s.Text)) errors.Add(where + "instruct needs text.");
                        break;

                    case StepType.Observe:
                        if (s.Questions.Count == 0) errors.Add(where + "observe needs at least one question.");
                        var qids = new HashSet<string>();
                        foreach (var q in s.Questions)
                        {
                            if (string.IsNullOrWhiteSpace(q.Id) || !qids.Add(q.Id))
                                errors.Add(where + "every question needs a unique id.");
                            if (string.IsNullOrWhiteSpace(q.Prompt)) errors.Add(where + "question '" + q.Id + "' needs a prompt.");
                            if (q.AllAnswers.Count < 2) errors.Add(where + "question '" + q.Id + "' needs at least two answers.");
                            if (q.AllAnswers.Count > 9) errors.Add(where + "question '" + q.Id + "' has more than nine answers.");
                        }
                        break;

                    case StepType.Set:
                    case StepType.Blank:
                    case StepType.ReadIdentity:
                        if (Mode == ScenarioMode.SimHub)
                            errors.Add(where + s.Type + " needs standalone mode; in SimHub mode FanaBridge owns the outputs.");
                        if (s.Type == StepType.Set) ValidateSet(s, where, errors);
                        if (s.Type == StepType.Blank && !BlankOutputs.Contains(s.Output))
                            errors.Add(where + "blank output must be one of " + string.Join(", ", BlankOutputs) + ".");
                        break;

                    case StepType.Wait:
                        if (s.Ms == null || s.Ms < 0) errors.Add(where + "wait needs ms.");
                        break;

                    case StepType.Software:
                        var allowed = Mode == ScenarioMode.SimHub ? SimHubActions : StandaloneActions;
                        if (!allowed.Contains(s.Action))
                            errors.Add(where + "in " + Mode + " mode, action must be one of " + string.Join(", ", allowed) + ".");
                        break;
                }
            }
            return errors;
        }

        private void CheckCondition(Condition? c, int index, string where, List<string> errors)
        {
            if (c == null) return;
            if ((c.Is == null) == (c.Not == null))
            {
                errors.Add(where + "a condition needs exactly one of is or not.");
                return;
            }
            var target = Steps.Take(index).FirstOrDefault(s => s.Id == c.StepId);
            var question = target?.Questions.FirstOrDefault(q => q.Id == c.QuestionId);
            if (question == null)
            {
                errors.Add(where + "condition '" + c.Answer + "' must name an earlier step.question.");
                return;
            }
            string value = c.Is ?? c.Not!;
            if (!question.AllAnswers.Contains(value))
                errors.Add(where + "condition '" + c.Answer + "' tests '" + value + "', which is not one of its answers.");
        }

        private static void ValidateSet(Step s, string where, List<string> errors)
        {
            if (!SetOutputs.Contains(s.Output))
            {
                errors.Add(where + "set output must be one of " + string.Join(", ", SetOutputs) + ".");
                return;
            }
            try
            {
                Rig.OutputCommands.Validate(s);
            }
            catch (ArgumentException ex)
            {
                errors.Add(where + ex.Message);
            }
        }
    }

    public sealed class ScenarioException : Exception
    {
        public ScenarioException(IEnumerable<string> errors)
            : base(string.Join(Environment.NewLine, errors))
        {
            Errors = errors.ToList();
        }

        public IReadOnlyList<string> Errors { get; }
    }
}
