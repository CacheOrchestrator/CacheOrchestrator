"""Test the samples and labs the way a user runs them. See README.md."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import json
from pathlib import Path
import sys
import tempfile
import time

import labs
import solo
from lib import results


def main():
    suites = ["solo", "labs"]
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("suites", nargs="*", default=suites, help=f"any of {', '.join(suites)}; all by default")
    parser.add_argument("-k", help="run only scenarios whose name contains this text")
    parser.add_argument("--json", type=Path, help="write all results to this file")
    options = parser.parse_args()
    started = time.time()
    chosen = lambda items: [i for i in items if not options.k or options.k in i.__name__]

    with tempfile.TemporaryDirectory(prefix="co-e2e-", ignore_cleanup_errors=True) as work:
        solo.WORK = labs.WORK = work
        if "solo" in options.suites:
            with ThreadPoolExecutor(5) as pool:
                list(pool.map(lambda f: results.run(f"solo/{f.__name__}", f), chosen(solo.SCENARIOS)))
            for f in chosen(solo.ALONE):
                results.run(f"solo/{f.__name__}", f)

        if "labs" in options.suites:
            for f in chosen(labs.SCENARIOS):  # the labs share host ports
                results.run(f"labs/{f.__name__}", f)

    if options.json:
        options.json.write_text(json.dumps(results.items, indent=1, ensure_ascii=False), "utf-8")
    count = lambda state: sum(i["state"] == state for i in results.items)
    print(f"\n{count('ok')} passed, {count('FAIL')} failed, {count('note')} known limits observed "
          f"in {time.time() - started:.0f} s")
    return 1 if count("FAIL") or not count("ok") else 0


if __name__ == "__main__":
    sys.exit(main())
