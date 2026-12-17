import http from 'k6/http';
import { fail } from 'k6';

export const BASE_URL = (__ENV.BASE_URL || 'http://host.docker.internal:18081').replace(/\/+$/, '');

export function fakeIp(seed) {
  const n = Math.abs(Math.floor(seed)) + 1;
  const third = Math.floor(n / 250) % 250;
  const fourth = (n % 250) + 1;
  return `10.200.${third}.${fourth}`;
}

export function authHeaders(token, ip, extra = {}) {
  const headers = {
    'Content-Type': 'application/json',
    'X-Forwarded-For': ip,
    ...extra,
  };
  if (token) {
    headers.Authorization = `Bearer ${token}`;
  }
  return headers;
}

export function parseGuidBody(body) {
  const parsed = JSON.parse(body);
  if (typeof parsed === 'string') {
    return parsed;
  }
  if (parsed && typeof parsed.id === 'string') {
    return parsed.id;
  }
  fail(`Unexpected GUID response body: ${body}`);
}

export function getDevAccountCredentials() {
  const at = String.fromCharCode(64);
  const adminEmail = __ENV.ADMIN_EMAIL || `admin${at}ticketing.local`;
  const organizerEmail = __ENV.ORGANIZER_EMAIL || `organizer${at}ticketing.local`;

  const adminPass =
    __ENV.ADMIN_PASS ||
    __ENV.ADMIN_CRED ||
    ['Admin', at, '123', '456'].join('');

  const organizerPass =
    __ENV.ORGANIZER_PASS ||
    __ENV.ORGANIZER_CRED ||
    ['Organizer', at, '123'].join('');

  return { adminEmail, adminPass, organizerEmail, organizerPass };
}

export function login(email, pass, ipSeed = 1) {
  const res = http.post(
    `${BASE_URL}/api/identity/login`,
    JSON.stringify({ email, password: pass }),
    { headers: authHeaders(null, fakeIp(ipSeed)) }
  );

  if (res.status !== 200) {
    fail(`Login failed for ${email}: HTTP ${res.status} - ${res.body}`);
  }

  return res.json();
}

export function registerCustomers(count, runTag) {
  const at = String.fromCharCode(64);
  const runtimePass = ['Perf', 'Run', at, runTag.slice(-6), 'A1'].join('');
  const users = [];
  const batchSize = 10;

  for (let offset = 0; offset < count; offset += batchSize) {
    const end = Math.min(offset + batchSize, count);
    const reqs = [];

    for (let i = offset; i < end; i++) {
      const email = `perf_${runTag}_${i}${at}perf.local`;
      const fullName = `Perf Buyer ${i}`;
      const ip = fakeIp(500 + i);

      reqs.push({
        method: 'POST',
        url: `${BASE_URL}/api/identity/register`,
        body: JSON.stringify({
          email,
          fullName,
          password: runtimePass,
          phoneNumber: `090${String(1000000 + i).slice(-7)}`,
        }),
        params: {
          headers: authHeaders(null, ip),
          tags: { step: 'setup_register' },
        },
      });
    }

    const responses = http.batch(reqs);
    for (let j = 0; j < responses.length; j++) {
      const idx = offset + j;
      const res = responses[j];
      if (res.status !== 201) {
        fail(`Customer register failed at index ${idx}: HTTP ${res.status} - ${res.body}`);
      }
      const data = res.json();
      users.push({
        accessToken: data.accessToken,
        userId: data.userId,
        email: data.email,
        fullName: data.fullName,
        ip: fakeIp(500 + idx),
      });
    }
  }

  return users;
}

export function provisionPerfEventAndTier({
  runTag,
  name = 'Perf Tier',
  price = 250000,
  totalQuantity = 100,
  maxPerOrder = 5,
  venueCapacity = 50000,
}) {
  const creds = getDevAccountCredentials();
  const organizerAuth = login(creds.organizerEmail, creds.organizerPass, 10);
  const adminAuth = login(creds.adminEmail, creds.adminPass, 11);

  const catRes = http.get(`${BASE_URL}/api/categories`, {
    headers: authHeaders(null, fakeIp(12)),
    tags: { step: 'setup_categories' },
  });
  if (catRes.status !== 200) {
    fail(`GET /api/categories failed: HTTP ${catRes.status} - ${catRes.body}`);
  }
  const categories = catRes.json();
  if (!Array.isArray(categories) || categories.length === 0) {
    fail('No categories found in database. Ensure migrations and DataSeeder ran.');
  }
  const categoryId = categories[0].id;

  const venueRes = http.post(
    `${BASE_URL}/api/venues`,
    JSON.stringify({
      name: `Perf Venue ${runTag}`,
      address: '100 Perf Street',
      city: 'Ho Chi Minh City',
      capacity: Math.max(venueCapacity, totalQuantity),
    }),
    {
      headers: authHeaders(organizerAuth.accessToken, fakeIp(13)),
      tags: { step: 'setup_venue' },
    }
  );
  if (venueRes.status !== 201) {
    fail(`POST /api/venues failed: HTTP ${venueRes.status} - ${venueRes.body}`);
  }
  const venueId = parseGuidBody(venueRes.body);

  const now = Date.now();
  const startsAt = new Date(now + 10 * 24 * 60 * 60 * 1000).toISOString();
  const endsAt = new Date(now + 10 * 24 * 60 * 60 * 1000 + 3 * 60 * 60 * 1000).toISOString();

  const eventRes = http.post(
    `${BASE_URL}/api/events`,
    JSON.stringify({
      categoryId,
      venueId,
      title: `Perf Event ${runTag}`,
      description: 'Automated k6 performance test event',
      startsAt,
      endsAt,
    }),
    {
      headers: authHeaders(organizerAuth.accessToken, fakeIp(14)),
      tags: { step: 'setup_event' },
    }
  );
  if (eventRes.status !== 201) {
    fail(`POST /api/events failed: HTTP ${eventRes.status} - ${eventRes.body}`);
  }
  const eventId = parseGuidBody(eventRes.body);

  const tierRes = http.post(
    `${BASE_URL}/api/events/${eventId}/ticket-types`,
    JSON.stringify({
      name,
      price,
      totalQuantity,
      maxPerOrder: Math.min(maxPerOrder, totalQuantity),
    }),
    {
      headers: authHeaders(organizerAuth.accessToken, fakeIp(15)),
      tags: { step: 'setup_ticket_type' },
    }
  );
  if (tierRes.status !== 201) {
    fail(`POST /api/events/${eventId}/ticket-types failed: HTTP ${tierRes.status} - ${tierRes.body}`);
  }
  const tier = tierRes.json();

  const submitRes = http.post(`${BASE_URL}/api/events/${eventId}/submit`, null, {
    headers: authHeaders(organizerAuth.accessToken, fakeIp(16)),
    tags: { step: 'setup_submit' },
  });
  if (submitRes.status !== 204) {
    fail(`POST /api/events/${eventId}/submit failed: HTTP ${submitRes.status} - ${submitRes.body}`);
  }

  const approveRes = http.post(`${BASE_URL}/api/events/${eventId}/approve`, null, {
    headers: authHeaders(adminAuth.accessToken, fakeIp(17)),
    tags: { step: 'setup_approve' },
  });
  if (approveRes.status !== 204) {
    fail(`POST /api/events/${eventId}/approve failed: HTTP ${approveRes.status} - ${approveRes.body}`);
  }

  return {
    eventId,
    ticketTypeId: tier.id,
    totalQuantity,
    maxPerOrder,
    price,
    organizerToken: organizerAuth.accessToken,
  };
}

export function getTicketTypeSnapshot(eventId, ticketTypeId) {
  const res = http.get(`${BASE_URL}/api/events/${eventId}/ticket-types`, {
    headers: authHeaders(null, fakeIp(9999)),
    tags: { step: 'verify_inventory' },
  });

  if (res.status !== 200) {
    fail(`Failed to fetch ticket types for verification: HTTP ${res.status} - ${res.body}`);
  }

  const list = res.json();
  const match = Array.isArray(list) ? list.find((t) => t.id === ticketTypeId) : null;
  if (!match) {
    fail(`TicketType ${ticketTypeId} not found in GET /api/events/${eventId}/ticket-types`);
  }
  return match;
}

export function verifyInventoryInvariant(label, snapshot, expectedCapacity) {
  const capacity = snapshot.capacity;
  const sold = snapshot.soldQuantity || 0;
  const reserved = snapshot.reservedQuantity || 0;
  const available = snapshot.quantityAvailable;

  const expectedAvail = capacity - sold - reserved;
  const oversellDetected =
    capacity !== expectedCapacity ||
    sold + reserved > capacity ||
    available < 0 ||
    available !== expectedAvail;

  console.log(
    `[INVENTORY CHECK - ${label}] capacity=${capacity}, sold=${sold}, reserved=${reserved}, available=${available}, oversell=${oversellDetected}`
  );

  if (oversellDetected) {
    fail(
      `Inventory invariant violated (${label}): capacity=${capacity} (expected ${expectedCapacity}), sold=${sold}, reserved=${reserved}, available=${available}`
    );
  }
  return true;
}
