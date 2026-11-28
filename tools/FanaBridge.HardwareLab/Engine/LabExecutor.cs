using System;
using System.Threading;
using System.Threading.Tasks;
using FanaBridge.HardwareLab.Rig;
using FanaBridge.HardwareLab.Scenarios;

namespace FanaBridge.HardwareLab.Engine
{
    /// <summary>Runs automated steps against the rig (standalone) or the machine (both modes).</summary>
    internal sealed class LabExecutor : IStepExecutor
    {
        private readonly StandaloneRig? _rig;
        private readonly SoftwareActions _software;

        public LabExecutor(StandaloneRig? rig, SoftwareActions software)
        {
            _rig = rig;
            _software = software ?? throw new ArgumentNullException(nameof(software));
        }

        public async Task<StepResult> ExecuteAsync(Step step, CancellationToken ct)
        {
            switch (step.Type)
            {
                case StepType.Wait:
                    await Task.Delay(step.Ms ?? 0, ct).ConfigureAwait(false);
                    return StepResult.Success();
                case StepType.Set:
                    return await Rig.SetAsync(step, ct).ConfigureAwait(false);
                case StepType.Blank:
                    return await Rig.BlankAsync(step.Output!, ct).ConfigureAwait(false);
                case StepType.ReadIdentity:
                    return await Rig.ReadIdentityAsync(step, ct).ConfigureAwait(false);
                case StepType.Software:
                    switch (step.Action)
                    {
                        case "labDisconnect": return await Rig.DisconnectAsync(ct).ConfigureAwait(false);
                        case "labReconnect": return await Rig.ReconnectAsync(ct).ConfigureAwait(false);
                        default: return await _software.RunAsync(step.Action!, ct).ConfigureAwait(false);
                    }
                default:
                    return StepResult.Failure(step.Type + " is not an automated step.");
            }
        }

        private StandaloneRig Rig =>
            _rig ?? throw new InvalidOperationException("This step needs standalone mode.");
    }
}
