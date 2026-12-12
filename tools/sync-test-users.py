#!/usr/bin/env python3
"""Копирует учётные записи из боевой базы Триады в базу тестового стенда.

Логины, хеши и соли переносятся как есть, поэтому на стенде действуют
боевые пароли. Боевая база открывается только на чтение.

    python tools/sync-test-users.py
    python tools/sync-test-users.py --prod TriadaData/triada.db --test TriadaData/test/triada.db
    python tools/sync-test-users.py --dry-run
"""
import argparse
import sqlite3
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DEFAULT_PROD = ROOT / "TriadaData" / "triada.db"
DEFAULT_TEST = ROOT / "TriadaData" / "test" / "triada.db"


def columns(conn, table):
    return [row[1] for row in conn.execute(f"PRAGMA table_info({table})")]


def main():
    parser = argparse.ArgumentParser(description="Перенести пользователей с боевой базы на тестовый стенд.")
    parser.add_argument("--prod", default=str(DEFAULT_PROD), help="боевая база (только чтение)")
    parser.add_argument("--test", default=str(DEFAULT_TEST), help="база тестового стенда")
    parser.add_argument("--dry-run", action="store_true", help="показать, что изменится, но не записывать")
    args = parser.parse_args()

    prod = Path(args.prod).resolve()
    test = Path(args.test).resolve()
    if not prod.exists():
        sys.exit(f"Боевая база не найдена: {prod}")
    if not test.exists():
        sys.exit(f"База стенда не найдена: {test}\nСначала запустите стенд: tools\\test-stand.ps1 start")
    if prod == test:
        sys.exit("Источник и приёмник совпадают. Это опасно: укажите другую базу стенда.")

    src = sqlite3.connect(f"file:{prod}?mode=ro", uri=True)
    src.row_factory = sqlite3.Row
    dst = sqlite3.connect(test)

    try:
        src_cols = columns(src, "users")
        dst_cols = columns(dst, "users")
        if not dst_cols:
            sys.exit("В базе стенда нет таблицы users.")
        shared = [c for c in src_cols if c in dst_cols and c != "id"]
        if "login" not in shared:
            sys.exit("В базах нет колонки login.")

        rows = src.execute("SELECT * FROM users ORDER BY id").fetchall()
        added = updated = 0
        for row in rows:
            existing = dst.execute("SELECT id FROM users WHERE login=?", (row["login"],)).fetchone()
            if args.dry_run:
                if existing:
                    updated += 1
                else:
                    added += 1
                continue
            if existing:
                sets = ", ".join(f"{c}=?" for c in shared if c != "login")
                dst.execute(
                    f"UPDATE users SET {sets} WHERE id=?",
                    [row[c] for c in shared if c != "login"] + [existing[0]],
                )
                updated += 1
            else:
                marks = ", ".join("?" for _ in shared)
                dst.execute(
                    f"INSERT INTO users ({', '.join(shared)}) VALUES ({marks})",
                    [row[c] for c in shared],
                )
                added += 1
        if not args.dry_run:
            dst.commit()

        mode = "проверка без записи" if args.dry_run else "готово"
        print(f"{mode}: новых {added}, обновлено {updated}, всего в боевой базе {len(rows)}")
        print(f"Стенд: {test}")
        print("Пароли не выводятся. Демо-учётки стенда остаются.")
    finally:
        src.close()
        dst.close()


if __name__ == "__main__":
    main()
