# job-platform-job-svc

Job service for the Vietnam Job Platform: jobs, categories, companies, saved jobs, join requests, invite codes and recommendations. .NET 10, port 5002.

## Run

Prerequisites: `mise`, PostgreSQL (from the infra stack), and `GITHUB_TOKEN` with `read:packages` for NuGet restore.

```bash
mise trust && mise install
# export the variables below, then:
dotnet run --project src/Job.Api -- migrate     # also seeds categories
mise run run          # http://localhost:5002/health
```

## Test

```bash
mise run build && mise run test && mise run format
mise run ef-check
```

## Configuration

The service reads environment variables only; it does not load `.env`. `mise run sync-env` (bash, with the infra repo cloned next to this one) writes `.env` with the dev values.

| Variable | Notes |
|---|---|
| `DATABASE_URL_JOB` | Required |
| `Jwt__MetadataAddress` | Required outside Development. auth-svc discovery URL |
| `AUTH_SERVICE_URL`, `AUTH_INTERNAL_TOKEN_FOR_JOB` | Needed to approve company join requests |

Other settings: see [AGENTS.md](AGENTS.md).

## More

- Full stack: [job-platform-infra](https://github.com/dut-pbl6-2026/job-platform-infra#readme)
- Specification: [job-platform-docs](https://github.com/dut-pbl6-2026/job-platform-docs)
