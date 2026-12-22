# User-level tests of the samples and labs

These tests start the samples and labs the way their README files describe, send real HTTP requests and check what a client receives: the content, the status, the cache headers, and whether the source was read. Expectations come from the documentation.

They need Python 3.10 or later, the .NET 10 SDK and, for the `labs` suite, Docker.

```bash
dotnet build CacheOrchestrator.slnx -c Release
python tests/e2e/run.py            # everything
python tests/e2e/run.py solo       # Minimal and Playground, without Docker
python tests/e2e/run.py labs       # EF Core sample and labs 01 to 06
python tests/e2e/run.py labs -k lab04
```

The exit code is 0 only when every check passed. `info` lines are measurements, such as the time until a second instance shows a write. `--json results.json` stores all results.

| File | Contents |
|------|----------|
| `run.py` | Command line |
| `lib.py` | HTTP client, simulated browser cache, application processes, results |
| `solo.py` | Minimal and Playground: content, client cache, vary, domain settings, Admin API, load |
| `labs.py` | EF Core with PostgreSQL, labs, outages, Admin Console, edge |

The Playground runs from a temporary copy, so the tests never change the settings or the database in the repository. A lab does not start when its Compose project already exists, and the tests remove only the projects they started. The labs use fixed ports, so stop other programs on 5188, 5289, 5290, 6379 to 6381 and 9090 first.

The simulated browser follows the HTTP caching rules for `max-age`, `Age`, `no-store`, `no-cache`, `Vary` and `If-None-Match`. The tests do not click through the web pages.

## Failures that describe open problems

These checks fail until the behavior is changed or the documentation describes it:

- `edited_settings`: an invalid value saved while the application runs makes cached endpoints answer 500.
- `getting_started`: the Playground does not map its MVC controller, so `/api/reports/summary` returns the start page.
- `lab03`, `lab04`: a settings file saved on instance A is not applied on instance B.
- `lab02` to `lab04`: the first write after Redis stops leaves the old response in the in-memory Output Cache.
- `lab05`: every read waits for the Output Cache Redis while it is down.
