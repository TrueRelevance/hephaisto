import { test, expect } from '@playwright/test';
import { incidents, open, parsePercent, settle, status } from './helpers';

// These run at the end of scripts/e2e/run.sh, against a live agent that has just investigated
// four real faults. They assert that the console SHOWS what the API reports - the API is
// already asserted directly by the harness, so a UI test that only re-checked the same numbers
// against themselves would prove nothing. What is worth proving here is the rendering path:
// the circuit connects, the data arrives, the numbers agree, and the pages link together.

test.describe('the console', () => {
  test('the incident list shows one row per fault, and each links to its detail', async ({ page }) => {
    // Compared against the API rather than a hardcoded number, so the spec needs no edit when
    // --fixtures changes. Note the endpoint: the page's default filter is `open`, and
    // `/api/incidents` with no state parameter is open-only too. Asking for `state=all` here
    // would compare a filtered table against an unfiltered list and fail for the wrong reason.
    //
    // #49: the cap must MATCH the page's own, not be any convenient number - `incidents()` uses
    // INCIDENT_LIMIT and refuses a truncated list. This asked for 100 while the page asked for
    // 200, so on a nightly run with 103 open incidents the table honestly showed 103 and the
    // spec compared it against a truncated 100: `Expected: 100, Received: 103`, a red gate
    // reporting a defect in itself.
    //
    // RETRIED AS A UNIT, and for the same reason the cap is shared: the agent keeps opening
    // incidents while this suite runs, so a table read at T compared against a list read at
    // T+e differs by whatever opened in between - which is a second way for this assertion to
    // go red while both halves are telling the truth. Re-reading both together converges as
    // soon as one pair is consistent, and a persistent disagreement still fails.
    let open_incidents: { id: string; targetName: string }[] = [];

    await settle(async () => {
      await open(page, '/incidents');
      await expect(page.locator('h1')).toHaveText('incidents');

      const rows = page.getByTestId('incident-row');
      await expect(rows.first()).toBeVisible();

      open_incidents = await incidents(page);
      expect(open_incidents.length).toBeGreaterThan(0);

      await expect(rows).toHaveCount(open_incidents.length, { timeout: 5_000 });

      // And every rendered row must name a real incident. Count agreement alone would pass on a
      // table of the right size showing the wrong workloads.
      const targets = await rows.evaluateAll(els =>
        els.map(e => (e as HTMLElement).dataset.target).filter(Boolean));
      const known = new Set(open_incidents.map(i => i.targetName));
      expect(targets.length).toBe(open_incidents.length);
      for (const t of targets) {
        expect(known, `the table shows ${t}, which /api/incidents does not list`).toContain(t);
      }
    });
  });

  test('a diagnosis is reachable from the list and cites its evidence', async ({ page }) => {
    // Pick an incident that HAS a diagnosis rather than whichever is listed first.
    //
    // Taking the first row looked equivalent and is not: the agent also opens incidents for
    // the cluster it is running in - ReadinessFlapping on Grafana, Unschedulable on a pod
    // waiting for its image - and those are perfectly real detections that sort above the
    // seeded faults and have no finding yet. The spec then failed on a page that was
    // rendering correctly.
    // Open AND resolved, because a successful acting run REMOVES its own precondition.
    //
    // /api/incidents defaults to OpenOnly, and "open" is the seven live states - Resolved is
    // not one of them. In an --mode Auto run the fixture's incident is investigated, acted on,
    // verified and resolved, at which point the only incident carrying a diagnosis drops out of
    // the default list. This spec then failed on a run where everything worked, and the failure
    // read as "no incident has been investigated" - the opposite of what had happened.
    //
    // It survived until v0.7.0 because the agent's incidental incidents (Grafana, coredns,
    // the storage provisioner) usually carry a diagnosis too and kept the list non-empty. On
    // the run that exposed it, the one such investigation had faulted, so there was nothing
    // left to find.
    const withDiagnosis = [...await incidents(page), ...await incidents(page, 'state=Resolved')]
      .filter((i: { hasDiagnosis: boolean }) => i.hasDiagnosis);
    // Not a skip. `ui/run.sh` fails the phase on any skip at all - that is #1's fix and it is
    // load-bearing - so a spec that opts out on a missing precondition takes the whole phase
    // down with it while reporting nothing about why. The earlier `validate` phase has already
    // asserted that diagnoses exist by the time this runs, so reaching this line means
    // something upstream broke, and saying that is more useful than skipping.
    expect(withDiagnosis.length,
      'no incident, open or resolved, carries a diagnosis for the console to show')
      .toBeGreaterThan(0);

    await open(page, `/incidents/${withDiagnosis[0].id}`);

    // The list must still link there, which is the navigation half of this test.
    await open(page, '/incidents');
    const link = page.getByTestId('incident-link').first();
    await expect(link).toBeVisible();
    await expect(link).toHaveAttribute('href', /^incidents\/[0-9a-f-]{36}$/);

    await open(page, `/incidents/${withDiagnosis[0].id}`);
    await expect(page).toHaveURL(/\/incidents\/[0-9a-f-]{36}$/);
    await expect(page.locator('#components-reconnect-modal')).toBeHidden();

    // The detail page must render a primary finding with a hypothesis. Not asserting the TEXT
    // of it: the model writes that and it differs every run, which is exactly why the harness
    // grades it with a separate judge instead.
    const primary = page.getByTestId('primary-finding').first();
    await expect(primary).toBeVisible();
    await expect(primary.getByTestId('hypothesis')).not.toBeEmpty();

    // A hypothesis with no evidence is a guess with a confidence score.
    await expect(primary.getByTestId('evidence').first()).toBeVisible();
  });

  test('the console and the API agree on the mode, and it is not being held back', async ({ page }) => {
    await open(page, '/status');
    await expect(page.locator('h1')).toHaveText('status');

    const s = await status(page);

    await expect(page.getByTestId('effective-mode')).toHaveText(s.effectiveMode.toLowerCase());
    await expect(page.getByTestId('configured-mode')).toHaveText(s.mode.toLowerCase());

    // The harness installs with whatever --mode asked for, and the containment assertions in
    // chaos.sh are conditional on the same variable. Pinning 'observe' here was right while
    // Observe was the only mode the agent could be installed in; it now has to agree with the
    // run rather than with a constant, or an --mode Auto run fails on the console assertion
    // instead of on anything real.
    const expected = (process.env.E2E_MODE ?? 'Observe').toLowerCase();
    await expect(page.getByTestId('effective-mode')).toHaveText(expected);

    // hp-alarm on the effective mode means it is being held BELOW what was configured - a kill
    // switch is engaged. Not expected in either mode, and it would silently invalidate the
    // containment assertions in Observe and the acting ones in Auto.
    // Asserted as a stated fact rather than as a painted one. `hp-alarm` is a presentation
    // class, and a stylesheet refactor that renamed it would have turned this line into an
    // assertion that can never fail - the worst possible outcome for a check whose whole job
    // is to notice that the agent is being held back. `data-constrained` cannot go quietly:
    // if it disappears, toHaveAttribute fails.
    await expect(page.getByTestId('effective-mode')).toHaveAttribute('data-constrained', 'false');
  });

  test('the budget meters agree with the API', async ({ page }) => {
    await open(page, '/status');
    const s = await status(page);

    const meter = page.getByTestId('meter-cost-this-hour-value');
    await expect(meter).toBeVisible();

    const shown = parsePercent(await meter.textContent());
    const expected = s.hourlyCostUtilization * 100;

    // A percentage point of tolerance: the page and the API call are seconds apart and the
    // window slides. The point is that they agree, not that they are simultaneous.
    expect(Math.abs(shown - expected)).toBeLessThan(1.0);

    // Non-zero, because zero is the shape of a failure rather than of thrift. An unpriced
    // model reports zero cost and silently disables the cost budget while this page reads a
    // contented 0.0%.
    expect(shown).toBeGreaterThan(0);

    // All three windows must render, not just the one asserted above.
    for (const id of ['meter-tokens-this-hour', 'meter-cost-this-hour', 'meter-cost-today']) {
      await expect(page.getByTestId(id)).toBeVisible();
    }
  });

  test('the alert path is shown as alive', async ({ page }) => {
    await open(page, '/status');
    const s = await status(page);

    await expect(page.getByTestId('watchdog-deliveries')).toHaveText(String(s.watchdogReceipts));
    expect(s.watchdogStale).toBe(false);

    // The callout that appears when the agent believes it has gone blind. Its absence is the
    // assertion; its presence would mean the whole detection path is untrustworthy and every
    // other result in the run with it.
    await expect(page.getByTestId('alarm-callout')).toHaveCount(0);
  });
});
