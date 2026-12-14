"""Self-contained test for the disposable TLS endpoint. No global trust changes."""
import http.client
import json
from pathlib import Path
import ssl
import sys
import time
import uuid

root, port, action = Path(sys.argv[1]), int(sys.argv[2]), sys.argv[3]
context = ssl.create_default_context(cafile=str(root / 'server/server.crt'))


def call(path, payload=None, role='stager'):
    auth = json.loads((root / (role + '.credential')).read_text())
    conn = http.client.HTTPSConnection('127.0.0.1', port, context=context, timeout=5)
    try:
        conn.request('POST' if payload else 'GET', '/simulation/v1/' + path, json.dumps(payload) if payload else None,
                     {'Authorization': 'Bearer ' + auth['token'], 'X-Filing-Instance': auth['instance'],
                      'Content-Type': 'application/json'})
        response = conn.getresponse()
        if response.status != 200:
            raise ValueError('Unexpected HTTP status ' + str(response.status))
        return json.load(response)
    finally:
        conn.close()


for attempt in range(40):
    try:
        info = call('info')
        break
    # Docker may publish the port before Kestrel starts negotiating TLS.
    # Certificate verification errors must still fail immediately.
    except (ConnectionError, http.client.RemoteDisconnected, ssl.SSLEOFError):
        time.sleep(0.5)
else:
    raise RuntimeError('Service not ready')
if info['mode'] != 'SimulationOnly':
    raise ValueError('Unexpected mode')
receipt = root / 'test-receipt'
if action == 'submit':
    packet = {'year': 2026, 'edition': next(e.split('/')[1] for e in info['editions'] if e.startswith('2026/')), 'state': None, 'federal': [
        '1040 status=1 1a=50510 1z=50510 2b=0 8=0 9=50510 10=0 11a=50510 11b=50510 12e=16100 12f=0 13a=0 14=16100 15=34410 16=3883 18=3883 19=0 21=0 22=3883 23=0 24a=3883 24c=3883 25a=10268 25b=0 25c=0 25d=10268 26=0 28=0 33=10268 34=6385']}
    record = call('submissions', {'requestId': str(uuid.uuid4()), 'caseId': str(uuid.uuid4()),
                                  'packet': packet, 'federalId': None, 'synthetic': True})
    receipt.write_text(record['id'])
    call('submissions/' + record['id'] + '/approve',
         {'digest': record['digest'], 'confirmSimulation': True}, 'filer')
for _ in range(50):
    item = call('submissions/' + receipt.read_text())
    if item['phase'] == 'SimulatedAccepted' and item['simulationReference'].startswith('SIM-'):
        break
    time.sleep(0.2)
else:
    raise RuntimeError('Missing simulated acknowledgment')
events = call('changes')['items']
if sum(e['submission']['phase'] == 'SimulatedAccepted' for e in events) != 1:
    raise RuntimeError('Duplicate result')
print(action, 'verified over TLS. One synthetic acceptance.')
