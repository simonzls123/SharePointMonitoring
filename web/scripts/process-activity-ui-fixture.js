// Browser-only fixture for visual/interaction checks; does not contact or change a server.
async (page) => {
  const ticks = '639280656001234567';
  const session = '00000000-0000-0000-0000-000000000001';
  const proof = { status: 'Completed', kernelEventsLost: 0, clrEventsLost: 0, realTimeBuffersLost: 0,
    evidence: { cpuSamples: 100, cpuSamplesWithManagedMethod: 80, allocationSamples: 50,
      allocationSamplesWithManagedMethod: 45, gcCompleted: 2, droppedEvents: 0, malformedEvents: 0,
      rundownComplete: true, stacks: [
        { kind: 'Cpu', count: 80, sampledType: '', frames: [
          { method: 'FixtureJob.CalculateInvoiceTotals', module: 'FixtureJob.dll', signature: 'Int64 ()' },
          { method: 'FixtureJob.ExecuteCpuJob', module: 'FixtureJob.dll', signature: 'Void ()' },
          { address: '0x123456', method: null } ] },
        { kind: 'Allocation', count: 45, sampledType: 'System.Byte[]', frames: [
          { method: 'FixtureJob.BuildReportBuffer', module: 'FixtureJob.dll', signature: 'Byte[] ()' } ] }
      ] } };
  await page.unroute('**/api/**');
  await page.route('**/api/**', async route => {
    const url = new URL(route.request().url());
    if (!url.pathname.startsWith('/api/')) { await route.continue(); return; }
    const now = new Date().toISOString();
    let data = {};
    if (url.pathname === '/api/agents') data = { items: [{ id: 1, serverName: 'UI-FIXTURE-01', agentId: 'fixture-one' }, { id: 2, serverName: 'UI-FIXTURE-02', agentId: 'fixture-two' }] };
    else if (url.pathname.endsWith('/latest')) data = url.searchParams.get('serverId') === '2' ? { stale: true, canRequest: false, snapshot: null } : {
      observedUtc: now, stale: false, canRequest: true, snapshot: { state: 'Idle', totalProcesses: 100, inaccessibleProcesses: 2, items:
        Array.from({ length: 22 }, (_, i) => ({ processId: 1234 + i, startUtcTicks: ticks, name: i === 0 ? 'FixtureJob' : `FixtureProcess${i}`,
          cpuPercent: 40 - i, privateBytes: (1024 - i * 10) * 1048576, workingSetBytes: 900 * 1048576, privateGrowthBytes: i === 0 ? 10 * 1048576 : 0 })) } };
    else if (url.pathname.endsWith('/history')) data = Array.from({ length: 12 }, (_, i) => ({ observedUtc: new Date(Date.now() - (12 - i) * 60000).toISOString(), process: { cpuPercent: 20 + i, privateBytes: (800 + i * 20) * 1048576 } }));
    else if (url.pathname === '/api/process-activity/results') data = { total: 1, items: [{ sessionId: session, processId: 1234, mode: 'Auto', startedUtc: now, status: 'Completed' }] };
    else if (url.pathname.endsWith(`/results/${session}`)) data = { processId: 1234, startedUtc: now, mode: 'Auto', result: proof };
    else if (url.pathname.endsWith('/requests')) {
      if (route.request().method() === 'POST') {
        const body = route.request().postDataJSON();
        if (body.startUtcTicks !== ticks) throw new Error('Process start ticks lost precision in browser');
        data = { id: session, status: 'Queued' };
      } else data = [];
    }
    await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(data) });
  });
  await page.setViewportSize({ width: 1440, height: 1100 });
  await page.goto('http://127.0.0.1:5191/#/process-activity');
}
