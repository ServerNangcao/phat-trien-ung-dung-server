import http from 'k6/http';
import { check, sleep } from 'k6';
import { Rate } from 'k6/metrics';
import {
  BASE_URL,
  authHeaders,
  fakeIp,
  getTicketTypeSnapshot,
  provisionPerfEventAndTier,
  registerCustomers,
  verifyInventoryInvariant,
} from './lib/api.js';

const PEAK_VUS = Number(__ENV.PEAK_VUS || 160);
const TICKET_STOCK = Number(__ENV.TICKET_STOCK || 20000);

const serverErrorRate = new Rate('server_error_rate');

export const options = {
  setupTimeout: '240s',
  teardownTimeout: '60s',
  scenarios: {
    stress_ramp: {
      executor: 'ramping-vus',
      startVUs: 0,
      stages: [
        { duration: '30s', target: Math.min(20, PEAK_VUS) },
        { duration: '30s', target: Math.min(50, PEAK_VUS) },
        { duration: '30s', target: Math.min(80, PEAK_VUS) },
        { duration: '30s', target: Math.min(120, PEAK_VUS) },
        { duration: '30s', target: PEAK_VUS },
        { duration: '15s', target: 0 },
      ],
      gracefulRampDown: '10s',
    },
  },
  thresholds: {
    // Safety brake to protect the 2 vCPU / 4 GB VPS if saturation triggers 5xx or severe latency
    server_error_rate: [{ threshold: 'rate<0.05', abortOnFail: true, delayAbortEval: '15s' }],
    http_req_duration: [{ threshold: 'p(95)<3000', abortOnFail: true, delayAbortEval: '15s' }],
  },
};

function trackServerError(res) {
  serverErrorRate.add(res.status >= 500 || res.status === 0);
}

export function setup() {
  const runTag = `${Date.now()}`;
  const provisioned = provisionPerfEventAndTier({
    runTag,
    name: 'Stress Breakpoint Tier',
    price: 200000,
    totalQuantity: TICKET_STOCK,
    maxPerOrder: 5,
  });

  const users = registerCustomers(PEAK_VUS, runTag);

  return {
    runTag,
    eventId: provisioned.eventId,
    ticketTypeId: provisioned.ticketTypeId,
    ticketStock: TICKET_STOCK,
    users,
  };
}

export default function (data) {
  const buyer = data.users[(__VU - 1) % data.users.length];
  // Rotate X-Forwarded-For per iteration to stress backend DB/CPU without tripping IP rate limiters
  const iterIp = fakeIp(20000 + __VU * 1000 + __ITER);
  const idempotencyKey = `stress-${data.runTag}-${__VU}-${__ITER}`;

  const reserveRes = http.post(
    `${BASE_URL}/api/reservations`,
    JSON.stringify({
      eventId: data.eventId,
      ticketTypeId: data.ticketTypeId,
      quantity: 1,
    }),
    {
      headers: authHeaders(buyer.accessToken, iterIp, {
        'Idempotency-Key': idempotencyKey,
      }),
      tags: { step: 'stress_reserve' },
    }
  );
  trackServerError(reserveRes);
  if (!check(reserveRes, { 'reserve 201': (r) => r.status === 201 })) {
    sleep(0.5);
    return;
  }
  const reservationId = reserveRes.json().id;

  const orderRes = http.post(
    `${BASE_URL}/api/orders`,
    JSON.stringify({
      reservationId,
      name: buyer.fullName,
      email: buyer.email,
      phone: '0901234567',
    }),
    {
      headers: authHeaders(buyer.accessToken, iterIp),
      tags: { step: 'stress_order' },
    }
  );
  trackServerError(orderRes);
  if (!check(orderRes, { 'order 200': (r) => r.status === 200 })) {
    sleep(0.5);
    return;
  }
  const orderId = orderRes.json().orderId;

  const confirmRes = http.post(
    `${BASE_URL}/api/orders/${orderId}/confirm-mock`,
    null,
    {
      headers: authHeaders(buyer.accessToken, iterIp),
      tags: { step: 'stress_confirm' },
    }
  );
  trackServerError(confirmRes);
  check(confirmRes, { 'confirm 200': (r) => r.status === 200 });

  sleep(0.5);
}

export function teardown(data) {
  const snapshot = getTicketTypeSnapshot(data.eventId, data.ticketTypeId);
  verifyInventoryInvariant('03-stress-breakpoint', snapshot, data.ticketStock);
}
