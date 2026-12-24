// Run by src/load/run.ts inside the k6 container; everything it needs is in plan.json. Arrival
// rates are fixed, so a slow answer does not slow the next request down and hide itself.
import http from 'k6/http';
import { Counter } from 'k6/metrics';
import exec from 'k6/execution';

const plan = JSON.parse(open('/load/plan.json'));
const wrong = new Counter('wrong_status');
const routes = Object.fromEntries(plan.routes.map((route) => [route.name, route]));

const scenarios = {};
const thresholds = {};
for (const run of plan.scenarios) {
  scenarios[run.id] = {
    executor: 'constant-arrival-rate',
    exec: 'hit',
    rate: run.rate,
    timeUnit: '1s',
    duration: `${run.seconds}s`,
    preAllocatedVUs: run.vus,
    maxVUs: run.vus * 4,
    gracefulStop: '10s',
    env: { ROUTE: run.route, OFFSET: String(run.offset || 0) }
  };
  // A threshold that always holds: it is what makes k6 report the metric per scenario.
  thresholds[`http_req_duration{scenario:${run.id}}`] = ['max>=0'];
  thresholds[`http_reqs{scenario:${run.id}}`] = ['count>=0'];
  thresholds[`wrong_status{scenario:${run.id}}`] = ['count>=0'];
  thresholds[`dropped_iterations{scenario:${run.id}}`] = ['count>=0'];
}
thresholds['http_req_duration{phase:together}'] = ['max>=0'];

export const options = {
  scenarios,
  thresholds,
  discardResponseBodies: true,
  summaryTrendStats: ['med', 'p(95)', 'p(99)', 'max'],
  systemTags: ['scenario', 'status']
};

export function hit() {
  const route = routes[__ENV.ROUTE];
  // The shared pass starts further into the pool, so it does not repeat what the route's own pass asked.
  const together = exec.scenario.name.startsWith('together_');
  const at =
    exec.scenario.iterationInTest +
    (together ? route.rate * route.seconds : 0) +
    Number(__ENV.OFFSET);
  const response = http.get(plan.base + route.paths[at % route.paths.length], {
    headers: route.headers,
    redirects: 0,
    timeout: '60s',
    tags: { phase: together ? 'together' : 'alone' }
  });
  if (response.status !== route.status) wrong.add(1);
}

export function handleSummary(data) {
  return { '/load/summary.json': JSON.stringify(data.metrics) };
}
