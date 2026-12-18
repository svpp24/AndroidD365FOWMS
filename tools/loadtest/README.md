# Portal load test

200 people using the dev portal at once, as the portal's refresh timers call it (19 Dec 2026). It uses k6, free, run from this PC.

Test users LT01-LT20 are count supervisors of store LOADTEST (company BSP) only, with 10 released counts of 20 bins there.
BSP's real counts are never touched. Test passwords, authenticator keys and sessions are kept only in the git-ignored
`release/loadtest/`, and are never printed.

1. `python tools/loadtest/setup.py prepare`: makes the test passwords.
2. `python tools/loadtest/setup.py users`: an admin signs in in the terminal (password and code hidden), then the script creates the users, sets up their authenticators and makes the counts.
3. `python tools/loadtest/setup.py sessions`: a fresh sign-in of each user, just before the run.
4. `k6 run tools/loadtest/loadtest.js`: 5 minutes ramping to 200 virtual users, 30 minutes at peak, then 1 minute ramping down. `SMOKE=1` does a 1-minute check with 5 users.
5. `python tools/loadtest/setup.py remove`: makes the test users inactive and cancels the LOADTEST counts.

The results are `release/loadtest/summary.json`, with p50/p95/p99 per endpoint and the 429/503 counts.

The test never sends a bin from a handheld and never creates a journal, so it puts no load on D365FO.
