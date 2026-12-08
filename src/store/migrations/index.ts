import type { Database } from '../db.js';
import { transaction } from '../db.js';
import type { Clock } from '../util.js';
import { MIGRATION_001_INITIAL } from './migration-001-initial.js';
import { MIGRATION_002_TOKEN_CONFIG } from './migration-002-token-config.js';

/** A forward-only migration: a version number and the SQL that brings the schema to it. */
export interface Migration {
  version: number;
  name: string;
  sql: string;
}

/** Ordered list of forward-only migrations. Append new entries; never edit or reorder existing. */
export const MIGRATIONS: readonly Migration[] = [
  { version: 1, name: 'initial', sql: MIGRATION_001_INITIAL },
  { version: 2, name: 'token-config', sql: MIGRATION_002_TOKEN_CONFIG },
];

/** Ensure the migration-tracking table exists and carries the `name` column (added idempotently). */
function ensureMigrationsTable(db: Database): void {
  db.exec(`
    CREATE TABLE IF NOT EXISTS schema_migrations (
      version    INTEGER PRIMARY KEY,
      applied_at INTEGER NOT NULL,
      name       TEXT
    );
  `);
  const columns = db.prepare('PRAGMA table_info(schema_migrations)').all();
  if (!columns.some((c) => c.name === 'name')) {
    try {
      db.exec('ALTER TABLE schema_migrations ADD COLUMN name TEXT');
    } catch (err) {
      // A concurrent boot may have added the column between the check and the ALTER.
      if (!(err instanceof Error) || !/duplicate column name/i.test(err.message)) throw err;
    }
  }
}

/**
 * Compare recorded migrations with the code before anything is applied. Versions alone cannot tell
 * two branches that each added "migration 3" apart, so a recorded name that differs from this
 * build's name for that version fails fast. Rows without a name predate the column and are
 * backfilled from the code; versions this build does not know (applied by a newer build) are left
 * alone.
 */
function reconcileApplied(db: Database): void {
  const names = new Map(MIGRATIONS.map((m) => [m.version, m.name]));
  const rows = db.prepare('SELECT version, name FROM schema_migrations').all();
  for (const row of rows) {
    const version = Number(row.version);
    const expected = names.get(version);
    if (expected === undefined) continue;
    if (row.name === null) {
      db.prepare('UPDATE schema_migrations SET name = ? WHERE version = ?').run(expected, version);
    } else if (row.name !== expected) {
      throw new Error(
        `Database was migrated by a different build: version ${version} is '${expected}' here ` +
          `but '${String(row.name)}' in the database. Delete the database file (DB_PATH, default ` +
          `./data/entra-local.db) or point DB_PATH at a fresh file.`,
      );
    }
  }
}

/** Return the set of already-applied migration versions. */
function appliedVersions(db: Database): Set<number> {
  const rows = db.prepare('SELECT version FROM schema_migrations').all();
  return new Set(rows.map((r) => Number(r.version)));
}

/**
 * Apply all pending migrations in order, each inside its own transaction, recording the applied
 * version and name in `schema_migrations`. Idempotent: a re-boot against an up-to-date DB is a no-op.
 * Throws when an applied migration's recorded name differs from the code's.
 * Returns the list of versions applied during this call.
 */
export function runMigrations(db: Database, clock: Clock): number[] {
  ensureMigrationsTable(db);
  reconcileApplied(db);
  const applied = appliedVersions(db);
  const insert = db.prepare(
    'INSERT INTO schema_migrations (version, applied_at, name) VALUES (?, ?, ?)',
  );
  const pending = MIGRATIONS.filter((m) => !applied.has(m.version)).sort(
    (a, b) => a.version - b.version,
  );

  const ranVersions: number[] = [];
  for (const migration of pending) {
    transaction(db, () => {
      db.exec(migration.sql);
      insert.run(migration.version, clock(), migration.name);
    });
    ranVersions.push(migration.version);
  }
  return ranVersions;
}
