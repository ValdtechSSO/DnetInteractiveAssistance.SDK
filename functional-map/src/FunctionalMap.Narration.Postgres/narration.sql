-- Extensión opcional del catálogo. Los bytes de cada clip permanecen en el almacén privado.
CREATE TABLE IF NOT EXISTS fm_narration_manifests (
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    revision uuid NOT NULL,
    document jsonb NOT NULL,
    PRIMARY KEY (tenant_id, app_id)
);

CREATE TABLE IF NOT EXISTS fm_guide_editions (
    edition_id uuid PRIMARY KEY,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    app_version text NOT NULL,
    locale text NOT NULL,
    snapshot_id uuid NOT NULL,
    text_revision text NOT NULL,
    controls_revision text,
    public_version text,
    media_revision text,
    current_release boolean NOT NULL,
    UNIQUE (tenant_id, app_id, app_version, locale, current_release),
    UNIQUE (edition_id, tenant_id, app_id, snapshot_id),
    FOREIGN KEY (tenant_id, app_id) REFERENCES fm_narration_manifests,
    FOREIGN KEY (snapshot_id, app_id, app_version) REFERENCES fm_snapshots(snapshot_id, app_id, app_version)
);

CREATE TABLE IF NOT EXISTS fm_audio_assets (
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    fingerprint text NOT NULL,
    metadata jsonb NOT NULL,
    PRIMARY KEY (tenant_id, app_id, fingerprint),
    FOREIGN KEY (tenant_id, app_id) REFERENCES fm_narration_manifests
);

CREATE TABLE IF NOT EXISTS fm_step_narrations (
    edition_id uuid NOT NULL,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    snapshot_id uuid NOT NULL,
    feature_id text NOT NULL,
    step_id text,
    with_purpose boolean NOT NULL,
    optional_step boolean NOT NULL,
    text_sha256 text NOT NULL,
    approval jsonb NOT NULL,
    fingerprint text NOT NULL,
    FOREIGN KEY (edition_id, tenant_id, app_id, snapshot_id)
        REFERENCES fm_guide_editions(edition_id, tenant_id, app_id, snapshot_id) ON DELETE CASCADE,
    FOREIGN KEY (snapshot_id, feature_id) REFERENCES fm_features,
    FOREIGN KEY (snapshot_id, feature_id, step_id) REFERENCES fm_steps(snapshot_id, feature_id, step_id),
    FOREIGN KEY (tenant_id, app_id, fingerprint) REFERENCES fm_audio_assets
);
-- Los cierres tienen step_id nulo y son únicos por tarea.
CREATE UNIQUE INDEX IF NOT EXISTS fm_unique_narration ON fm_step_narrations
    (edition_id, feature_id, coalesce(step_id, ''), with_purpose, optional_step);
