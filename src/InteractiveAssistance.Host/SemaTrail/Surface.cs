using SemaTrail.Contracts.Runtime;
using Target = SemaTrail.Contracts.Target;

namespace InteractiveAssistance.Host;

public sealed partial class AssistanceHost
{
    private sealed partial class Session
    {
        private volatile Consumer? external;
        private bool planningActive;
        public bool IsSurface(SemaTrailSurface candidate) => ReferenceEquals(surface, candidate);

        public InteractiveAssistance.Agent.IProductKnowledgeProvider ProjectionKnowledge => Knowledge;
        public InteractiveAssistance.Agent.SearchProfile? ProjectionProfile => edition?.Profile;

        // Bajo host.gate. La asociación usa la referencia privada de la conexión, nunca el sessionId de la UI.
        public string? Bind(Consumer owner, SemaTrailPrincipal principal, SemaTrailOptions config, PublicGuideVersion? expected)
        {
            // Una edición privada no puede proyectarse sin la correspondencia pública de mapVersion.
            if (surface?.Publication is not null || expected is not null)
            {
                if (expected is null || edition is null || edition.Deployment != expected.Deployment ||
                    edition.Snapshot != expected.Snapshot || edition.Revision != expected.TextRevision ||
                    edition.PublicMapVersion != expected.MapVersion) return "NOT_AUTHORIZED";
            }
            if (!BelongsTo(principal.Subject) || start.AppId != config.AppId || start.AppVersion != config.BuildId ||
                start.Locale != "es-ES" || mode != AssistanceMode.Guided) return "NOT_AUTHORIZED";
            if (planningActive || paused || external is not null) return "BUSY";
            // El cambio de propietario revoca el vínculo de la guía integrada.
            if (surface is not null) surface.Guided = null;
            Invalidate();
            external = owner;
            return null;
        }

        public AuthorizedSession Intersect(AuthorizedSession agent) =>
            new(identity.UserId, identity.TenantId, identity.Capabilities.Intersect(agent.Capabilities, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal));

        public async Task<UiSnapshot?> ReadStateAsync(Consumer owner, CancellationToken ct)
        {
            // Al cerrar un diálogo, el render de la lista puede adelantar la revisión
            // entre el snapshot y su acuse. Repetir solo la lectura, una vez.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (attempt != 0) await Task.Delay(TimeSpan.FromMilliseconds(60), host.time, ct);
                if (await ObserveAsync(ct, owner) is not { } state) return null;
                if (!state.Partial && IsCurrent(state, owner)) return state;
            }
            return null;
        }

        public async ValueTask<bool> AllowedAsync(Consumer owner, UiSnapshot state, string action, Target target,
            CommandPayload payload, int timeout, CancellationToken ct)
        {
            var proposal = MakeCommand(sequence + 1, action, action == CommandNames.WaitForUser ? null : target,
                payload, state, TimeSpan.FromMilliseconds(timeout));
            var context = new PolicyContext(owner.Effective, mode, state) { IsDiscovery = true };
            return await host.policy.EvaluateAsync(context, proposal, ct) is null;
        }

        public Task<CommandResult> DispatchAsync(Consumer owner, string action, Target target, CommandPayload payload,
            UiSnapshot state, int timeout, CancellationToken ct) =>
            SendAsync(action, action == CommandNames.WaitForUser ? null : target, payload, state, ct,
                TimeSpan.FromMilliseconds(timeout), owner);

        public async Task ClearAsync(Consumer owner)
        {
            if (external != owner) return;
            Invalidate();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await channel.SendAsync(new Cancel { SessionId = start.SessionId }, timeout.Token);
        }

        public void Release(Consumer owner)
        {
            lock (host.gate) if (external == owner) { Invalidate(); external = null; }
        }
    }
}
