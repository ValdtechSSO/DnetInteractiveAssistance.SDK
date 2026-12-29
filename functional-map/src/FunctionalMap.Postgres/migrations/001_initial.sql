-- Todas las relaciones incluyen snapshot_id: ninguna fila puede apuntar a otro mapa.
CREATE TABLE fm_snapshots (
    snapshot_id     uuid PRIMARY KEY,
    app_id          text NOT NULL,
    app_version     text NOT NULL,
    fingerprint     text NOT NULL,
    source_revision text NOT NULL,
    schema_version  integer NOT NULL,
    status          text NOT NULL CHECK (status IN ('staged', 'published', 'superseded')),
    created_at      timestamptz NOT NULL DEFAULT now(),
    document        jsonb NOT NULL,
    UNIQUE (snapshot_id, app_id, app_version)
);

CREATE TABLE fm_nodes (
    snapshot_id uuid NOT NULL REFERENCES fm_snapshots ON DELETE CASCADE,
    node_id     text NOT NULL,
    node_kind   text NOT NULL,
    name        text NOT NULL,
    metadata    jsonb NOT NULL,
    PRIMARY KEY (snapshot_id, node_id)
);

CREATE TABLE fm_edges (
    snapshot_id  uuid NOT NULL,
    from_node_id text NOT NULL,
    to_node_id   text NOT NULL,
    edge_kind    text NOT NULL,
    certainty    text NOT NULL,
    PRIMARY KEY (snapshot_id, from_node_id, edge_kind, to_node_id),
    FOREIGN KEY (snapshot_id, from_node_id) REFERENCES fm_nodes ON DELETE CASCADE,
    FOREIGN KEY (snapshot_id, to_node_id) REFERENCES fm_nodes ON DELETE CASCADE
);
CREATE INDEX fm_edges_in ON fm_edges (snapshot_id, to_node_id, edge_kind);

CREATE TABLE fm_evidence (
    snapshot_id uuid NOT NULL REFERENCES fm_snapshots ON DELETE CASCADE,
    evidence_id text NOT NULL,
    extractor   text NOT NULL,
    file        text NOT NULL,
    line        integer NOT NULL,
    col         integer NOT NULL,
    file_sha256 text NOT NULL,
    quality     text NOT NULL,
    PRIMARY KEY (snapshot_id, evidence_id)
);

CREATE TABLE fm_node_evidence (
    snapshot_id uuid NOT NULL,
    node_id     text NOT NULL,
    evidence_id text NOT NULL,
    PRIMARY KEY (snapshot_id, node_id, evidence_id),
    FOREIGN KEY (snapshot_id, node_id) REFERENCES fm_nodes ON DELETE CASCADE,
    FOREIGN KEY (snapshot_id, evidence_id) REFERENCES fm_evidence ON DELETE CASCADE
);

CREATE TABLE fm_features (
    snapshot_id uuid NOT NULL REFERENCES fm_snapshots ON DELETE CASCADE,
    feature_id  text NOT NULL,
    title       text NOT NULL,
    PRIMARY KEY (snapshot_id, feature_id)
);

-- words: raíces normalizadas por la aplicación, las mismas que usa la consulta.
CREATE TABLE fm_feature_aliases (
    snapshot_id uuid NOT NULL,
    feature_id  text NOT NULL,
    alias       text NOT NULL,
    words       text[] NOT NULL,
    PRIMARY KEY (snapshot_id, feature_id, alias),
    FOREIGN KEY (snapshot_id, feature_id) REFERENCES fm_features ON DELETE CASCADE
);
CREATE INDEX fm_feature_aliases_words ON fm_feature_aliases USING gin (words);

CREATE TABLE fm_steps (
    snapshot_id uuid NOT NULL,
    feature_id  text NOT NULL,
    ordinal     integer NOT NULL,
    step_id     text NOT NULL,
    target_node text NOT NULL,
    status      text NOT NULL,
    PRIMARY KEY (snapshot_id, feature_id, ordinal),
    UNIQUE (snapshot_id, feature_id, step_id),
    FOREIGN KEY (snapshot_id, feature_id) REFERENCES fm_features ON DELETE CASCADE,
    FOREIGN KEY (snapshot_id, target_node) REFERENCES fm_nodes ON DELETE CASCADE
);

CREATE TABLE fm_step_evidence (
    snapshot_id uuid NOT NULL,
    feature_id  text NOT NULL,
    step_id     text NOT NULL,
    evidence_id text NOT NULL,
    PRIMARY KEY (snapshot_id, feature_id, step_id, evidence_id),
    FOREIGN KEY (snapshot_id, feature_id, step_id) REFERENCES fm_steps (snapshot_id, feature_id, step_id) ON DELETE CASCADE,
    FOREIGN KEY (snapshot_id, evidence_id) REFERENCES fm_evidence ON DELETE CASCADE
);

-- Un único mapa vigente por build; la clave impide publicar el de otra aplicación o versión.
CREATE TABLE fm_published (
    app_id      text NOT NULL,
    app_version text NOT NULL,
    snapshot_id uuid NOT NULL,
    PRIMARY KEY (app_id, app_version),
    FOREIGN KEY (snapshot_id, app_id, app_version) REFERENCES fm_snapshots (snapshot_id, app_id, app_version)
);
