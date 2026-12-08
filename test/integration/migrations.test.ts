import { randomUUID } from 'node:crypto';
import { mkdirSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import type { Database } from '../../src/store/db.js';
import { openDatabase } from '../../src/store/db.js';
import { MIGRATIONS, runMigrations } from '../../src/store/migrations/index.js';
import { TMP_DIR } from '../helpers/constants.js';

const opened: { db: Database; path: string }[] = [];

afterEach(() => {
  for (const { db, path } of opened.splice(0)) {
    db.close();
    rmSync(path, { force: true });
    rmSync(`${path}-wal`, { force: true });
    rmSync(`${path}-shm`, { force: true });
  }
});

function newDb(): Database {
  mkdirSync(TMP_DIR, { recursive: true });
  const path = join(TMP_DIR, `${randomUUID()}.db`);
  const db = openDatabase(path);
  opened.push({ db, path });
  return db;
}

function recorded(db: Database): { version: number; name: string | null }[] {
  return (
    db.prepare('SELECT version, name FROM schema_migrations ORDER BY version').all() as {
      version: number;
      name: string | null;
    }[]
  ).map((r) => ({ version: Number(r.version), name: r.name }));
}

/** A database written before `schema_migrations.name` existed: schema applied, versions without names. */
function legacyDb(): Database {
  const db = newDb();
  db.exec(
    'CREATE TABLE schema_migrations (version INTEGER PRIMARY KEY, applied_at INTEGER NOT NULL);',
  );
  for (const m of MIGRATIONS) {
    db.exec(m.sql);
    db.prepare('INSERT INTO schema_migrations (version, applied_at) VALUES (?, 1)').run(m.version);
  }
  return db;
}

const expectedRows = MIGRATIONS.map((m) => ({ version: m.version, name: m.name }));

describe('migration runner: recorded names', () => {
  it('a fresh database records every version with its name and is idempotent', () => {
    const db = newDb();
    expect(runMigrations(db, () => 1)).toEqual(MIGRATIONS.map((m) => m.version));
    expect(recorded(db)).toEqual(expectedRows);
    expect(runMigrations(db, () => 2)).toEqual([]);
  });

  it('a database created before the name column is backfilled without error or re-applying', () => {
    const db = legacyDb();
    expect(runMigrations(db, () => 2)).toEqual([]);
    expect(recorded(db)).toEqual(expectedRows);
  });

  it('a recorded name that differs from the code fails fast, before any migration runs', () => {
    const db = newDb();
    // Version 1 applied by "another build" under a different name; version 2 is still pending.
    db.exec(MIGRATIONS[0]!.sql);
    db.exec(
      'CREATE TABLE schema_migrations (version INTEGER PRIMARY KEY, applied_at INTEGER NOT NULL, name TEXT);',
    );
    db.prepare('INSERT INTO schema_migrations (version, applied_at, name) VALUES (1, 1, ?)').run(
      'something-else',
    );
    expect(() => runMigrations(db, () => 2)).toThrow(
      /version 1 is 'initial' here but 'something-else' in the database.*DB_PATH/,
    );
    expect(recorded(db)).toEqual([{ version: 1, name: 'something-else' }]);
  });

  it('a version unknown to this build (applied by a newer build) is left alone', () => {
    const db = newDb();
    runMigrations(db, () => 1);
    db.prepare('INSERT INTO schema_migrations (version, applied_at, name) VALUES (999, 1, ?)').run(
      'from-the-future',
    );
    expect(runMigrations(db, () => 2)).toEqual([]);
    expect(recorded(db)).toEqual([...expectedRows, { version: 999, name: 'from-the-future' }]);
  });
});
