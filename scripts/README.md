# Load test (k6)

`loadtest.js` drives the running API with [k6](https://k6.io).

## Install k6

```powershell
winget install k6 --source winget   # Windows
```

```bash
brew install k6                     # macOS
sudo apt-get install k6             # Debian/Ubuntu, after adding the k6 apt repo (see k6 docs)
```

Or use Docker: `docker run --rm -i --network host grafana/k6 run - < scripts/loadtest.js`.

## Run

Start Postgres and the API first:

```powershell
docker compose up -d
dotnet run --project src/IdemPipeline.Sample -c Release   # listens on http://localhost:5080
```

Then, from the repo root:

```powershell
k6 run scripts/loadtest.js
k6 run -e BASE_URL=http://localhost:5080 scripts/loadtest.js   # different host/port
```

The whole run takes about 2 minutes: 90 s of steady load, then the duplicate storm.

## Scenarios

| Scenario | What it does | Pass condition |
|---|---|---|
| `steady` | Ramps to 500 virtual users over 30 s, holds 60 s. Each request is `POST /api/charges` with a fresh `Idempotency-Key`, `X-Tenant-Id: loadtest`, body `{"amount": 12.34, "currency": "USD"}`. | p95 latency < 500 ms, failed requests < 1% |
| `storm` | One user sends the **same** request (same key, same body) 10 times in parallel. | exactly 1 × `201`, the other 9 are `200` (stored response replayed) or `409` (the winner was still running) |

## Reading the output

At the end k6 prints a summary. The lines that matter:

- `http_req_duration{scenario:steady}`: look at `p(95)`. It must be under 500 ms.
- `http_req_failed{scenario:steady}`: the share of non-2xx/3xx responses. It must be under 1%.
- `checks{scenario:storm}`: must be 100%. The `storm_created`, `storm_duplicates` and `storm_unexpected` counters
  show the split (expected 1 / 9 / 0), and a `storm key=...` log line repeats it.
- A threshold that fails is reported as failed, and k6 exits with a non-zero code.

Afterwards you can confirm the storm left one charge:

```bash
curl -H "X-Tenant-Id: loadtest" "http://localhost:5080/api/charges?limit=1"
```

Notes:
- Each run adds roughly tens of thousands of charges to the `loadtest` tenant. `docker compose down -v` wipes them.
- Run the API in Release and with `Logging:LogLevel:Default=Warning` for realistic numbers. Per-request console
  logging is a large part of the cost at 500 VUs.
- The default Postgres connection pool (100) is smaller than 500 VUs, so some requests queue for a connection.
  That queueing shows up in the latency numbers.
