"""Acceptance of jobs/provenance/delivery using an existing part, without parameter edits."""
import argparse
import json
from pathlib import Path
import importlib.util

spec = importlib.util.spec_from_file_location('automation_client', Path(__file__).with_name('test-automation.py'))
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)
Client, step, digest = module.Client, module.step, module.digest

parser = argparse.ArgumentParser()
parser.add_argument('--exe', type=Path, required=True)
parser.add_argument('--part', type=Path, required=True)
parser.add_argument('--output', type=Path, required=True)
args = parser.parse_args()
output = args.output.resolve()
output.mkdir(parents=True, exist_ok=True)
client = Client(args.exe.resolve())
report = {'status': 'running', 'server': client.info}
original = None
job = None
try:
    names = {item['name'] for item in client.request('tools/list', {})['tools']}
    assert 'deliver_modeling_job' in names and 'create_toolbox_spur_gear' in names
    report['toolCount'] = len(names)
    client.call('solid_works_connect')
    original = client.call('get_active_document')
    part = str(args.part.resolve())
    original_hash = digest(part)
    client.call('open_document', path=part)
    client.target_path = part
    job = client.call('start_modeling_job', outputDirectory=str(output), name='workflow-check')
    job_id = job['id']
    client.target_path = job['workingPath']
    initial = job['checkpoints'][0]['id']
    sources = [{'name': 'Width@HoldingSke', 'value': 16, 'unit': 'mm', 'sourceKind': 'specified',
                'sourceReference': 'existing test fixture'},
               {'name': 'TrialRadius', 'value': 78, 'unit': 'mm', 'sourceKind': 'assumed',
                'sourceReference': 'test fixture', 'reason': 'metadata round trip only'}]
    client.call('set_parameter_sources', sourcesJson=json.dumps(sources))
    assert len(client.call('get_parameter_sources')) == 2
    batch = [step('plane', 'select_by_name', {'name': 'Plane3', 'type': 'PLANE'}),
             step('sketch', 'insert_sketch', {'name': 'MCP_JobCutSketch'}),
             step('circle', 'add_circle', {'cx': .03, 'cy': .03, 'radius': .002}),
             step('finish', 'finish_sketch'),
             step('cut', 'extrude_cut', {'depth': .02, 'endCondition': 1, 'flipDirection': True}, True)]
    result = client.call('execute_modeling_batch', jobId=job_id, stepsJson=json.dumps(batch))
    assert result['status'] == 'succeeded', result
    saved = client.call('create_modeling_checkpoint', jobId=job_id, label='verified-cut')
    model = client.call('get_model_parameters')
    baseline = {item['name'] for item in model['features']}
    failure = [step('plane', 'select_by_name', {'name': 'Plane3', 'type': 'PLANE'}),
               step('temporary-sketch', 'insert_sketch', {'name': 'MCP_DiscardAfterFailure'}),
               step('temporary-circle', 'add_circle', {'cx': .04, 'cy': .03, 'radius': .001}),
               step('finish', 'finish_sketch'),
               step('fail', 'select_by_name', {'name': 'MCP_MISSING_PLANE', 'type': 'PLANE'}),
               step('must-not-run', 'rebuild')]
    result = client.call('execute_modeling_batch', jobId=job_id, stepsJson=json.dumps(failure))
    assert result['status'] == 'rolled_back', result
    assert len(result['steps']) == 5
    restored = {item['name'] for item in client.call('get_model_parameters')['features']}
    assert restored == baseline and 'MCP_DiscardAfterFailure' not in restored
    client.call('restore_modeling_checkpoint', jobId=job_id, checkpointId=initial)
    initial_features = {item['name'] for item in client.call('get_model_parameters')['features']}
    assert 'MCP_JobCutSketch' not in initial_features
    client.call('restore_modeling_checkpoint', jobId=job_id, checkpointId=saved['id'])
    assert len(client.call('get_parameter_sources')) == 2
    job = client.call('deliver_modeling_job', jobId=job_id, frontPlaneName='Plane3', cleanupTemporaryFiles=True)
    client.target_path = None
    assert job['status'] == 'cleaned', job
    assert not job['cleanupError'] and len(job['artifacts']) == 6
    assert all(Path(artifact['path']).stat().st_size > 0 for artifact in job['artifacts'])
    assert not Path(job['directory'], '.work').exists()
    assert client.call('cleanup_modeling_job', jobId=job_id, dryRun=True)['files'] == []
    assert digest(part) == original_hash
    report.update(status='passed', job=job, sourcePreserved=True, rollbackVerified=True)
    print('PASS: existing-part batch, rollback, metadata, delivery and cleanup; ' + str(len(names)) + ' MCP tools', flush=True)
except Exception as error:
    report.update(status='failed', error=str(error), job=job)
    raise
finally:
    if isinstance(original, dict) and original.get('Path'):
        try:
            client.call('open_document', path=original['Path'])
        except Exception as error:
            report['restoreOriginalError'] = str(error)
    report['calls'] = client.calls
    (output / 'workflow-acceptance-report.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
    client.close()
