# Code review guidance

HomePort is a self-hosted homepage portal and gate for a household or a small business, run by an admin. It's
plain ASP.NET Core and Blazor in C#, written to be easy to read ("civil C#").

When you review a pull request, report these, most important first:

1. Security problems: authentication or authorization bypasses, secrets leaking (to logs, the browser or responses),
   injection, SSRF, open redirects, missing CSRF or origin checks, and weakened headers or CSP.
2. Data loss or corruption, including database migrations and imports.
3. Crashes and unhandled exceptions on realistic input.
4. Wrong behaviour a user or admin would hit.
5. Flaky or order-dependent tests, or tests that don't test what they claim.
6. Docs that contradict the code.

Please don't comment on:

- naming, wording or style in code or docs, or refactors that don't fix a bug;
- races that need two admins acting within the same second, unless the result is a security hole;
- items the pull request description lists under "Known follow-ups", unless they are a security problem (item 1).
  Security problems always get raised.

Put related points in one comment. Say how a problem could actually happen, not just that it might.
