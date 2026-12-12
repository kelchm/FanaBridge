using System;
using System.Threading;
using System.Threading.Tasks;
using FanaBridge.Lab.Hosting;
using FanaBridge.Lab.Rig;
using FanaBridge.Lab.Scenarios;

namespace FanaBridge.Lab.Engine
{
    /// <summary>
    /// Runs automated steps: the ones that drive the base go to the rig, and
    /// software steps go to the host, which is the only one that knows how.
    /// </summary>
    internal sealed class LabExecutor : IStepExecutor
    {
        private readonly ILabHostSession _host;

        public LabExecutor(ILabHostSession host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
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
                    return await _host.RunActionAsync(step.Action!, ct).ConfigureAwait(false);
                default:
                    return StepResult.Failure(step.Type + " is not an automated step.");
            }
        }

        private LabRig Rig =>
            _host.Rig ?? throw new InvalidOperationException("This step needs standalone mode.");
    }
}
