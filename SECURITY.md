# Security and privacy

Use [private vulnerability reporting](https://github.com/ValdtechSSO/DnetInteractiveAssistance.SDK/security/advisories/new) when enabled. If unavailable, request a private contact from the maintainers without disclosing details in a public issue. Include version, affected component, expected policy and synthetic reproduction steps. Omit tenant data, recordings, tokens and real maps. The current preview is the maintenance target. A maintainer coordinates triage, a private fix, regression tests and an advisory as appropriate.

Treat the browser, providers, external agents, imported maps and model output as untrusted. Bind identity, tenant, origin, control version and permissions on the server. Validate commands on the client and enforce all writes in the business API. Keep application values out of the catalog, use short-lived media grants and revoke them on logout. Never commit secrets, publish private maps as static assets or expose a sample identity server. Use the local examples only on loopback. Review the [threat model](docs/security/model.md).

Para comunicar una vulnerabilidad, usa el canal privado de GitHub. Si aún no está disponible, pide un contacto privado sin revelar detalles. Comparte únicamente datos ficticios y la versión afectada.
