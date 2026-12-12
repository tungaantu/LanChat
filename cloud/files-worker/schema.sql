-- D1 ledger for the LanChat file store (see src/index.ts).
CREATE TABLE IF NOT EXISTS objects (
  key     TEXT PRIMARY KEY,          -- "{ws}/{blobId}" = R2 object key
  ws      TEXT NOT NULL,
  size    INTEGER NOT NULL,          -- bytes reserved/stored
  created INTEGER NOT NULL,          -- ms since epoch
  expires INTEGER NOT NULL,          -- ms since epoch; the hourly cron deletes after this
  done    INTEGER NOT NULL DEFAULT 0 -- 1 once the upload finished
);
CREATE INDEX IF NOT EXISTS objects_expires ON objects (expires);
CREATE TABLE IF NOT EXISTS ops (
  day  TEXT NOT NULL,                -- UTC yyyy-mm-dd
  kind TEXT NOT NULL,                -- put | get
  n    INTEGER NOT NULL,
  PRIMARY KEY (day, kind)
);
