#!/usr/bin/env python3
"""One-off, 2026-11-29: copy devjamin's data from MariaDB 10.11 into Postgres.

The Postgres schema must already exist and be empty: it is made by the
InitialPostgres migration (the app runs it at startup, or apply
`dotnet ef migrations script --idempotent` with psql). Rows are copied as
JSON, so HTML, newlines and quotes travel unchanged, in one transaction.
Then every row and every column is read back from both databases in the
same text form and compared; any difference fails the run.

    scripts/mariadb-to-postgres.py copy   --mariadb "CMD" --psql "CMD"
    scripts/mariadb-to-postgres.py verify --mariadb "CMD" --psql "CMD"

--mariadb is a client command that reaches the devjamin database, e.g.
  "mariadb --defaults-extra-file=$HOME/devjamin-migration/host.cnf devjamin"
--psql is a psql command, e.g.
  "docker compose exec -T db psql -U devjamin -d devjamin"
Nothing is written to MariaDB. Needs only Python 3 and the two clients.
"""
import argparse
import hashlib
import json
import secrets
import shlex
import subprocess
import sys

SKIP = {"__EFMigrationsHistory"}  # each database has its own migration history


def mariadb(cmd, sql):
    out = subprocess.run(
        shlex.split(cmd) + ["--default-character-set=utf8mb4", "-N", "-B", "-r", "-e", sql],
        check=True, capture_output=True, text=True, encoding="utf-8").stdout
    return [line for line in out.split("\n") if line != ""]


def psql(cmd, sql):
    out = subprocess.run(
        shlex.split(cmd) + ["-X", "-q", "-A", "-t", "-v", "ON_ERROR_STOP=1"],
        input=sql, check=True, capture_output=True, text=True, encoding="utf-8").stdout
    return [line for line in out.split("\n") if line != ""]


def q(name):
    return '"' + name.replace('"', '""') + '"'


def pg_schema(cmd):
    """{table: [(column, data_type, is_identity)]} in column order, and FK edges."""
    rows = psql(cmd, """
        SELECT json_build_object('t', table_name, 'c', column_name, 'type', data_type,
                                 'identity', is_identity = 'YES')
        FROM information_schema.columns
        WHERE table_schema = 'public'
          AND table_name IN (SELECT table_name FROM information_schema.tables
                             WHERE table_schema = 'public' AND table_type = 'BASE TABLE')
        ORDER BY table_name, ordinal_position;""")
    tables = {}
    for r in map(json.loads, rows):
        if r["t"] not in SKIP:
            tables.setdefault(r["t"], []).append((r["c"], r["type"], r["identity"]))
    deps = {t: set() for t in tables}
    for r in map(json.loads, psql(cmd, """
        SELECT json_build_object('t', conrelid::regclass::text, 'ref', confrelid::regclass::text)
        FROM pg_constraint WHERE contype = 'f' AND connamespace = 'public'::regnamespace;""")):
        t, ref = r["t"].strip('"'), r["ref"].strip('"')
        if t in deps and ref != t:
            deps[t].add(ref)
    return tables, deps


def maria_schema(cmd):
    tables = {}
    for line in mariadb(cmd, """
        SELECT JSON_OBJECT('t', table_name, 'c', column_name, 'type', data_type)
        FROM information_schema.columns WHERE table_schema = DATABASE()
        ORDER BY table_name, ordinal_position;"""):
        r = json.loads(line)
        if r["t"] not in SKIP:
            tables.setdefault(r["t"], {})[r["c"]] = r["type"]
    return tables


def check_same_shape(pg, maria):
    problems = []
    if set(pg) != set(maria):
        problems.append(f"tables differ: only in Postgres {sorted(set(pg) - set(maria))}, "
                        f"only in MariaDB {sorted(set(maria) - set(pg))}")
    for t in sorted(set(pg) & set(maria)):
        pc, mc = {c for c, _, _ in pg[t]}, set(maria[t])
        if pc != mc:
            problems.append(f"{t}: columns only in Postgres {sorted(pc - mc)}, "
                            f"only in MariaDB {sorted(mc - pc)}")
    if problems:
        sys.exit("Schemas don't match, nothing copied:\n  " + "\n  ".join(problems))


def topo(deps):
    order, seen = [], set()

    def visit(t, path=()):
        if t in seen:
            return
        if t in path:
            sys.exit(f"FK cycle through {t}")
        for d in sorted(deps[t]):
            visit(d, path + (t,))
        seen.add(t)
        order.append(t)

    for t in sorted(deps):
        visit(t)
    return order


# Both sides render every value as the same text: timestamps as UTC with
# microseconds, booleans as 0/1, json as its stored text, the rest as text.
def maria_expr(col, mtype):
    c = f"`{col}`"
    if mtype in ("datetime", "timestamp"):
        return f"DATE_FORMAT({c}, '%Y-%m-%d %H:%i:%s.%f')"
    return f"CAST({c} AS CHAR)"


def pg_expr(col, ptype):
    c = q(col)
    if ptype == "timestamp with time zone":
        return f"to_char({c} AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS.US')"
    if ptype == "timestamp without time zone":
        return f"to_char({c}, 'YYYY-MM-DD HH24:MI:SS.US')"
    if ptype == "boolean":
        return f"{c}::int::text"
    return f"{c}::text"


def maria_rows(cmd, table, cols, maria_types):
    obj = ", ".join(f"'{c}', {maria_expr(c, maria_types[c])}" for c in cols)
    return [json.loads(l) for l in mariadb(cmd, f"SELECT JSON_OBJECT({obj}) FROM `{table}`;")]


def pg_rows(cmd, table, cols, pg_types):
    obj = ", ".join(f"'{c}', {pg_expr(c, pg_types[c])}" for c in cols)
    return [json.loads(l) for l in psql(cmd, f"SELECT json_build_object({obj}) FROM {q(table)};")]


def canon(rows):
    lines = sorted(json.dumps(r, sort_keys=True, ensure_ascii=False) for r in rows)
    return lines, hashlib.sha256("\n".join(lines).encode()).hexdigest()[:16]


def copy(args):
    pg, deps = pg_schema(args.psql)
    maria = maria_schema(args.mariadb)
    check_same_shape(pg, maria)
    order = topo(deps)

    nonempty = [t for t in order if psql(args.psql, f"SELECT 1 FROM {q(t)} LIMIT 1;")]
    if nonempty:
        sys.exit(f"Postgres already has rows in {nonempty}; refusing to copy over them.")

    sql = ["BEGIN;", "SET LOCAL TimeZone = 'UTC';"]
    for t in order:
        cols = [c for c, _, _ in pg[t]]
        types = {c: ty for c, ty, _ in pg[t]}
        rows = maria_rows(args.mariadb, t, cols, maria[t])
        count = int(mariadb(args.mariadb, f"SELECT COUNT(*) FROM `{t}`;")[0])
        if len(rows) != count:
            sys.exit(f"{t}: read {len(rows)} rows but MariaDB counts {count}")
        print(f"  {t}: {count} rows")
        if not rows:
            continue
        data = json.dumps(rows, ensure_ascii=False)
        tag = "$d" + secrets.token_hex(8) + "$"
        assert tag not in data
        rec = ", ".join(f"{q(c)} text" for c in cols)
        sel = ", ".join(f"r.{q(c)}::{types[c]}" for c in cols)
        sql.append(f"INSERT INTO {q(t)} ({', '.join(map(q, cols))}) "
                   f"SELECT {sel} FROM json_to_recordset({tag}{data}{tag}::json) AS r({rec});")
        for c, _, ident in pg[t]:
            if ident:
                sql.append(f"SELECT setval(pg_get_serial_sequence('{q(t)}', '{c}'), "
                           f"COALESCE(MAX({q(c)}), 0) + 1, false) FROM {q(t)};")
    sql.append("COMMIT;")
    psql(args.psql, "\n".join(sql))
    print("Copied. Verifying…")
    return verify(args)


def verify(args):
    pg, _ = pg_schema(args.psql)
    maria = maria_schema(args.mariadb)
    check_same_shape(pg, maria)
    bad = []
    print(f"  {'table':<24}{'MariaDB':>9}{'Postgres':>10}  content hash (both sides)")
    for t in sorted(pg):
        cols = [c for c, _, _ in pg[t]]
        m_lines, m_hash = canon(maria_rows(args.mariadb, t, cols, maria[t]))
        p_lines, p_hash = canon(pg_rows(args.psql, t, cols, {c: ty for c, ty, _ in pg[t]}))
        same = m_lines == p_lines
        print(f"  {t:<24}{len(m_lines):>9}{len(p_lines):>10}  {m_hash} {p_hash} {'OK' if same else 'DIFFERENT'}")
        if not same:
            bad.append(t)
    if bad:
        sys.exit(f"MISMATCH in {bad}")
    print("Every row and column matches.")


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("action", choices=["copy", "verify"])
    p.add_argument("--mariadb", required=True)
    p.add_argument("--psql", required=True)
    args = p.parse_args()
    (copy if args.action == "copy" else verify)(args)


if __name__ == "__main__":
    main()
