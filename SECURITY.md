# Security policy

Tracewright runs elevated (Administrator or SYSTEM). Please report security issues **privately** through GitHub's
[private vulnerability reporting](../../security/advisories/new) instead of opening a public issue.

What's in scope:
- privilege escalation
- binary or DLL planting
- writes or reads under `%ProgramData%\Tracewright` by non-admins
- anything that makes Tracewright change the system without explicit confirmation
- data leaving the machine

You should get an acknowledgement within 7 days.
