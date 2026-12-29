# From a question to a guide

1. Complete [UI setup and Chromium installation](../README.md).
2. Edit the [English guide](../samples/guided/guia.en-US.json). In task `crear-proceso`, change the `explain` text for `Board/OpenEditor`. Keep the Templates tab before the button. When you reorder steps, check that each target is visible at that point. Review the [Spanish text](../samples/guided/guia.json).
3. Run `tests/run-guide.sh`. It analyzes the project with Roslyn, extracts the UI and localized labels, validates the actions, creates matching `map.json` and `controls.json` files, starts the host and checks both locales in Chromium. Update test expectations if you edit an asserted phrase.
4. Adapt [the executable recipe](../tests/run-guide.sh) to your project, build, revision, resources, views and actions. Deploy the controls and map as a pair. Exercise [PostgreSQL publishing](../tests/run-functional-map.sh) in a temporary database only.

## Integrate the host

Start an HTTPS session. Resolve identity, tenant, rights and expiry on the server and bind one compatible edition to each tab. Load the widget from a fixed trusted origin. Check origin and authentication before upgrading to WSS. The host receives the question and UI state, resolves intent, checks the step proposed by ProcedureAgent and waits for the UI result. Your business API checks write permissions again. Revoke sessions and media grants on logout. External guidance needs separate consent.

Use a text editor or an optional editor such as Studio. Local files work independently. Replace all local test identities before deployment.

## Media and operations

The [HTTPS example](../samples/media-reference/Program.cs) separates narration and dictation grants. Voice starts off. Download nothing until the user opts in. When wording changes, invalidate the old clip, synthesize the reviewed text in the correct language and approve the replacement for that step. Keep text visible on failure. Request the microphone on a user gesture, send audio when recording ends and let the user edit or cancel the draft before sending it.

If pointing fails, check target IDs and the controls hash. For restore problems check the pinned revisions and `artifacts/local-nuget`. Stage the new host, widget, controls and map together. Keep the last working combination for rollback. [Full walkthrough](https://sematrail.com/implementations).
