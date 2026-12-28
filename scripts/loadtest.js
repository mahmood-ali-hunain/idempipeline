// k6 load test for IdemPipeline. See scripts/README.md.
//
//   k6 run scripts/loadtest.js
//   k6 run -e BASE_URL=http://localhost:5080 scripts/loadtest.js
//
// Scenario "steady": ramp to 500 VUs over 30 s, hold 60 s. Every request has a fresh key, so every
//   request is a new charge (201).
// Scenario "storm": after "steady" finishes, one VU fires the SAME request 10 times in parallel.
//   Exactly one must create the charge (201); the other nine must be duplicates: 200 (stored response
//   replayed) or 409 (the winner was still running).

import http from 'k6/http';
import { check } from 'k6';
import { Counter } from 'k6/metrics';

const BASE_URL = __ENV.BASE_URL || 'http://localhost:5080';
const TENANT = 'loadtest';
const BODY = JSON.stringify({ amount: 12.34, currency: 'USD' });

const stormCreated = new Counter('storm_created');
const stormDuplicates = new Counter('storm_duplicates');
const stormUnexpected = new Counter('storm_unexpected');

export const options = {
  scenarios: {
    steady: {
      executor: 'ramping-vus',
      exec: 'steady',
      startVUs: 0,
      stages: [
        { duration: '30s', target: 500 },
        { duration: '60s', target: 500 },
      ],
      gracefulRampDown: '5s',
    },
    storm: {
      executor: 'per-vu-iterations',
      exec: 'storm',
      vus: 1,
      iterations: 1,
      startTime: '100s', // after "steady" (90 s + ramp-down), so the two don't skew each other
      maxDuration: '30s',
    },
  },
  thresholds: {
    // Scoped to "steady": the storm's 409s are expected, not failures.
    'http_req_duration{scenario:steady}': ['p(95)<500'],
    'http_req_failed{scenario:steady}': ['rate<0.01'],
    'checks{scenario:storm}': ['rate==1'],
    storm_unexpected: ['count==0'],
  },
};

function newKey(prefix) {
  return `${prefix}-${__VU}-${__ITER}-${Date.now()}-${Math.random().toString(36).slice(2, 10)}`;
}

function chargeRequest(key, extraParams) {
  return {
    method: 'POST',
    url: `${BASE_URL}/api/charges`,
    body: BODY,
    params: Object.assign(
      {
        headers: {
          'Content-Type': 'application/json',
          'Idempotency-Key': key,
          'X-Tenant-Id': TENANT,
        },
      },
      extraParams || {},
    ),
  };
}

export function steady() {
  const req = chargeRequest(newKey('steady'));
  const res = http.request(req.method, req.url, req.body, req.params);
  check(res, { 'steady: 201 Created': (r) => r.status === 201 });
}

export function storm() {
  const key = newKey('storm');
  // 200/409 are the expected duplicate answers, so k6 shouldn't count them as failed requests.
  const params = { responseCallback: http.expectedStatuses(200, 201, 409) };
  const responses = http.batch(Array.from({ length: 10 }, () => chargeRequest(key, params)));

  let created = 0;
  let duplicates = 0;
  let unexpected = 0;
  for (const r of responses) {
    if (r.status === 201) created++;
    else if (r.status === 200 || r.status === 409) duplicates++;
    else unexpected++;
  }

  stormCreated.add(created);
  stormDuplicates.add(duplicates);
  stormUnexpected.add(unexpected);

  check(null, {
    'storm: exactly 1 x 201': () => created === 1,
    'storm: 9 x 200 or 409': () => duplicates === 9,
  });
  console.log(`storm key=${key}: created=${created} duplicates=${duplicates} unexpected=${unexpected}`);
}
