# PolskiYol API

The API requires the .NET 10 SDK and SQL Server. Configure the connection string
and JWT options using the keys in `backend/api/appsettings.json.env.example`.

Apply migrations from the repository root before starting the API. Use a
10.x version of the EF Core CLI compatible with the project's packages.

```sh
dotnet ef database update --project backend/api
dotnet run --project backend/api
```

The API seeds roles at startup, so run migrations before starting the first
instance. Back up an existing database and test its upgrade on a copy first.

During an upgrade from the original schema, a missing payment due date is set
to the last day of the recorded month. Invalid periods or duplicate payments
for one student and month stop the migration. Reconcile those records against
the source data before retrying.

Legacy teacher and student profiles keep their original IDs and relationships.
Each receives a credentialless Identity record. A deployment with legacy
profiles needs a verified mapping from those records to real accounts before
those users can sign in to their existing profiles.

The teacher who issued a payment retains access to that payment after student
reassignment. The new teacher can create payments for subsequent months.

Run the Release test suite against a test SQL Server using the configuration
in `.github/workflows/api-integration.yml`.
