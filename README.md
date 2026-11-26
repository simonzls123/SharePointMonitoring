# SharePointMonitoring

SharePointMonitoring contains the monitoring API, collection agents, background worker, SQL schema, Vue dashboard, and SharePoint document archive and preview components.

- **src/** contains the .NET services, Rust preview gateway, and DMS Office editor.
- **web/** contains the Vue monitoring console.
- **sql/** contains SQL Server schema and migration scripts.
- **deploy/** and **tools/** contain configuration examples and deployment utilities.

Open SharePointMonitoring.sln with the SDK required by its project files. Configure endpoints and credentials for your environment before running any deployment script. SharePoint server object model integrations use Microsoft.SharePoint.dll from a local SharePoint installation via the SharePointSomReferencePath build property.

See the DMS Office and Rust gateway READMEs for preview setup, and the accompanying third-party notices for dependencies. The editor uses bundled fonts when supplemental fonts are unavailable.
