import http from 'k6/http';
import { check, fail } from 'k6';
import { Counter } from 'k6/metrics';
import {
  BASE_URL,
  authHeaders,
  fakeIp,
  getTicketTypeSnapshot,
  provisionPerfEventAndTier,
  registerCustomers,
  verifyInventoryInvariant,
} from './lib/api.js';

const CONCURRENCY = Number(__ENV.CONCURRENCY || 20);
const TICKET_STOCK = Number(__ENV.TICKET_STOCK || 50);

const idempOk = new Counter('idemp_ok_201');
const idempServerError = new Counter('idemp_server_error_5xx');
const idempUnexpected = new Counter('idemp_unexpected');

export const options = {
  setupTimeout: '120s',
  teardownTimeout: '60s',
  scenarios: {
    idempotency_storm: {
      executor: 'per-vu-iterations',
      vus: CONCURRENCY,
      iterations: 1,
      maxDuration: '30s',
    },
  },
  thresholds: {
    idemp_server_error_5xx: ['count==0'],
    idemp_unexpected: ['count==0'],
    idemp_ok_201: [`count==${CONCURRENCY}`],
    http_req_duration: ['p(95)<2000'],
  },
};

export function setup() {
  const runTag = `${Date.now()}`;
  const provisioned = provisionPerfEventAndTier({
    runTag,
    name: 'Idempotency Tier',
    price: 300000,
    totalQuantity: TICKET_STOCK,
    maxPerOrder: 5,
  });

  const users = registerCustomers(1, runTag);
  const sharedIdempotencyKey = `idemp-storm-${runTag}`;

  return {
    runTag,
    eventId: provisioned.eventId,
    ticketTypeId: provisioned.ticketTypeId,
    ticketStock: TICKET_STOCK,
    buyer: users[0],
    sharedIdempotencyKey,
  };
}

export default function (data) {
  // Use distinct X-Forwarded-For per VU so all 20 concurrent requests reach TicketingService
  // instead of being rejected by the 15 req/min/IP rate limiter.
  const ip = fakeIp(30000 + __VU);

  const res = http.post(
    `${BASE_URL}/api/reservations`,
    JSON.stringify({
      eventId: data.eventId,
      ticketTypeId: data.ticketTypeId,
      quantity: 1,
    }),
    {
      headers: authHeaders(data.buyer.accessToken, ip, {
        'Idempotency-Key': data.sharedIdempotencyKey,
      }),
      tags: { step: 'idempotency_reserve' },
    }
  );

  if (res.status === 201) {
    idempOk.add(1);
  } else if (res.status >= 500 || res.status === 0) {
    idempServerError.add(1);
  } else {
    idempUnexpected.add(1);
    console.error(`Unexpected idempotency status ${res.status}: ${res.body}`);
  }

  check(res, {
    'status is 201': (r) => r.status === 201,
    'has reservation id': (r) => r.status === 201 && Boolean(r.json().id),
  });
}

export function teardown(data) {
  const snapshot = getTicketTypeSnapshot(data.eventId, data.ticketTypeId);
  verifyInventoryInvariant('04-idempotency-storm', snapshot, data.ticketStock);

  const expectedReserved = 1;
  const expectedAvailable = data.ticketStock - 1;
  if (snapshot.reservedQuantity !== expectedReserved || snapshot.quantityAvailable !== expectedAvailable) {
    fail(
      `Idempotency storm failed: expected reserved=1 & available=${expectedAvailable}, got reserved=${snapshot.reservedQuantity} & available=${snapshot.quantityAvailable}`
    );
  }
}
