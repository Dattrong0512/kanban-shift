-- 0011: D11 findings UI. The user's "resolved" ticks per review finding; tracking only, never part of a gate.

CREATE TABLE finding_marks (
    review_id   TEXT    NOT NULL REFERENCES review_results(id) ON DELETE CASCADE,
    finding_id  TEXT    NOT NULL,
    resolved_at INTEGER NOT NULL,
    PRIMARY KEY (review_id, finding_id)
) STRICT;
