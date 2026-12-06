# Security Policy

Do not report security vulnerabilities in public issues. Contact the repository owner privately through GitHub to coordinate a report and remediation.

Never include COS credentials, cookies, complete signed URLs, personal media, or unredacted diagnostic logs in reports.

The local task database protects source URLs and COS presigned URLs with Windows DPAPI for the current Windows user. Do not copy `tasks.db` to another account as a way to transfer tasks; protected links can only be decrypted by the account that created them.
