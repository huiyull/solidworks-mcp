"""Exercise automation through the real Hub/proxy MCP path on isolated parts.

Usage: python scripts/test-automation.py --exe <candidate exe> --output <test folder>
Requires a running, licensed SolidWorks and the candidate Hub (or no Hub).
Never stops a Hub itself; deployment controls the selected server version.
"""
import argparse
import hashlib
import json
import queue
import subprocess
import threading
import time
from pathlib import Path


class Client:
    def __init__(self, exe):
        self.process = subprocess.Popen([str(exe), '--proxy', '--client', 'Automation acceptance test'],
                                        stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                        creationflags=subprocess.CREATE_NO_WINDOW)
        self.messages = queue.Queue()
        self.next_id = 0
        self.calls = []
        self.errors = []
        self.target_path = None
        threading.Thread(target=self.read_stdout, daemon=True).start()
        threading.Thread(target=lambda: self.errors.extend(self.process.stderr), daemon=True).start()
        self.info = self.request('initialize', {'protocolVersion': '2024-11-05', 'capabilities': {},
                                                'clientInfo': {'name': 'Automation acceptance test', 'version': '1'}})
        self.send({'jsonrpc': '2.0', 'method': 'notifications/initialized', 'params': {}})

    def read_stdout(self):
        for line in self.process.stdout:
            try:
                self.messages.put(json.loads(line))
            except json.JSONDecodeError:
                pass

    def send(self, message):
        self.process.stdin.write((json.dumps(message) + '\n').encode())
        self.process.stdin.flush()

    def request(self, method, params, timeout=120):
        self.next_id += 1
        request_id = self.next_id
        self.send({'jsonrpc': '2.0', 'id': request_id, 'method': method, 'params': params})
        end = time.monotonic() + timeout
        while time.monotonic() < end:
            try:
                message = self.messages.get(timeout=max(.1, end-time.monotonic()))
            except queue.Empty:
                raise TimeoutError(method)
            if message.get('id') == request_id:
                if 'error' in message:
                    raise RuntimeError(message['error'])
                return message['result']
        raise TimeoutError(method)

    def call(self, tool_name, allow_error=False, **arguments):
        bound_tools = {'get_model_parameters', 'set_model_dimensions', 'set_model_equation', 'set_model_feature_state',
                       'manage_model_configuration', 'get_parameter_sources', 'set_parameter_sources', 'start_modeling_job'}
        if self.target_path and tool_name in bound_tools:
            activated = self.call('open_document', path=self.target_path)
            assert activated['Document']['Path'].lower() == self.target_path.lower(), activated
        print('CALL ' + tool_name, flush=True)
        response = self.request('tools/call', {'name': tool_name, 'arguments': arguments})
        self.calls.append({'name': tool_name, 'arguments': arguments, 'response': response})
        if response.get('isError'):
            if allow_error:
                return response
            raise RuntimeError(response)
        text = '\n'.join(item.get('text', '') for item in response.get('content', []) if item.get('type') == 'text')
        try:
            return json.loads(text)
        except json.JSONDecodeError:
            return text

    def close(self):
        self.process.terminate()
        self.process.wait(timeout=15)


def dimension(model, name):
    return next(d for d in model['dimensions'] if d['name'] == name)


def step(identity, operation, arguments=None, checkpoint=False):
    return {'id': identity, 'operation': operation, 'arguments': arguments or {}, 'checkpointAfter': checkpoint}


def digest(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--exe', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    args = parser.parse_args()
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    client = Client(args.exe.resolve())
    original = None
    template = None
    report = {'status': 'running', 'server': client.info}
    try:
        listed = client.request('tools/list', {})['tools']
        names = {t['name'] for t in listed}
        expected = {'search_toolbox_templates', 'describe_toolbox_template', 'create_toolbox_part', 'create_toolbox_spur_gear',
                    'get_model_parameters', 'set_model_dimensions', 'set_model_equation', 'set_model_feature_state',
                    'manage_model_configuration', 'get_parameter_sources', 'set_parameter_sources', 'start_modeling_job',
                    'get_modeling_job', 'create_modeling_checkpoint', 'restore_modeling_checkpoint',
                    'execute_modeling_batch', 'deliver_modeling_job', 'cleanup_modeling_job'}
        assert expected <= names, sorted(expected-names)
        report['toolCount'] = len(names)
        client.call('solid_works_connect')
        original = client.call('get_active_document')
        original_path = original.get('Path') if isinstance(original, dict) else None
        original_hash = digest(original_path) if original_path and Path(original_path).exists() else None
        templates = client.call('search_toolbox_templates', query='spur gear', limit=100)
        template = next(t for t in templates if t['standard'] == 'GB' and t['supportsSpurGearGenerator'])
        template_hash = digest(template['path'])
        description = client.call('describe_toolbox_template', templatePath=template['path'])
        assert dimension(description['parameters'], 'Module@HoldingSke')['type'] == 0
        assert digest(template['path']) == template_hash
        if original_path:
            assert client.call('get_active_document')['Path'].lower() == original_path.lower()

        gear_path = str(output / ('gear-source-' + output.name + '.sldprt'))
        client.call('create_toolbox_spur_gear', outputPath=gear_path, moduleMm=1, teeth=190, faceWidthMm=16,
                    boreDiameterMm=14, hubDiameterMm=24, overallLengthMm=46, hubStyle='bothSides', templatePath=template['path'])
        client.target_path = gear_path
        model = client.call('get_model_parameters')
        assert abs(dimension(model, 'Diameter@BasProSke')['value']-192) < 1e-6
        assert abs(dimension(model, 'Width@HoldingSke')['value']-16) < 1e-6
        assert abs(dimension(model, 'Num_teeth@HoldingSke')['value']-190) < 1e-6
        active_config = model['configuration']
        client.call('set_model_dimensions', changesJson=json.dumps([{'name': 'Width@HoldingSke', 'value': 18, 'unit': 'mm'}]))
        assert abs(dimension(client.call('get_model_parameters'), 'Width@HoldingSke')['value']-18) < 1e-6
        bad = client.call('set_model_dimensions', allow_error=True,
                          changesJson=json.dumps([{'name': 'Num_teeth@HoldingSke', 'value': 190, 'unit': 'mm'}]))
        assert bad.get('isError') is True
        client.call('set_model_dimensions', changesJson=json.dumps([{'name': 'Width@HoldingSke', 'value': 16, 'unit': 'mm'}]))
        equation = client.call('set_model_equation', index=-1, expression='"MCP_SmokeValue" = 2mm')
        client.call('set_model_equation', index=equation['index'], expression='"MCP_SmokeValue" = 3mm')
        client.call('set_model_feature_state', name='Keyway', suppressed=True)
        client.call('manage_model_configuration', action='clone', name='MCP_SmokeConfig')
        client.call('manage_model_configuration', action='rename', name='MCP_SmokeConfig', newName='MCP_SmokeRenamed')
        client.call('manage_model_configuration', action='activate', name=active_config)
        sources = [{'name': 'Width@HoldingSke', 'value': 16, 'unit': 'mm', 'sourceKind': 'specified', 'sourceReference': 'acceptance fixture'},
                   {'name': 'TrialRecessRadius', 'value': 78, 'unit': 'mm', 'sourceKind': 'assumed',
                    'sourceReference': 'acceptance fixture', 'reason': 'Verify assumption metadata round trip'}]
        client.call('set_parameter_sources', sourcesJson=json.dumps(sources))
        assert len(client.call('get_parameter_sources')) == 2
        client.call('save_document', path=gear_path)
        source_hash = digest(gear_path)
        job = client.call('start_modeling_job', outputDirectory=str(output), name='automation-' + output.name)
        job_id = job['id']
        client.target_path = job['workingPath']
        initial = job['checkpoints'][0]['id']
        assert job['workingPath'].lower() != gear_path.lower()
        assert digest(gear_path) == source_hash
        batch = [step('resize', 'set_dimensions', {'changes': [{'name': 'Width@HoldingSke', 'value': 19, 'unit': 'mm'}]}, True),
                 step('plane', 'select_by_name', {'name': 'Plane3', 'type': 'PLANE'}),
                 step('sketch', 'insert_sketch', {'name': 'MCP_AcceptanceCutSketch'}),
                 step('circle', 'add_circle', {'cx': .03, 'cy': .03, 'radius': .002}),
                 step('finish', 'finish_sketch'),
                 step('cut', 'extrude_cut', {'depth': .02, 'endCondition': 1, 'flipDirection': True}, True)]
        result = client.call('execute_modeling_batch', jobId=job_id, stepsJson=json.dumps(batch))
        assert result['status'] == 'succeeded', result
        client.call('create_modeling_checkpoint', jobId=job_id, label='verified-cut')
        failure = [step('temporary-resize', 'set_dimensions', {'changes': [{'name': 'Width@HoldingSke', 'value': 21, 'unit': 'mm'}]}),
                   step('intentional-failure', 'select_by_name', {'name': 'MCP_DOES_NOT_EXIST', 'type': 'PLANE'}),
                   step('must-not-run', 'rebuild')]
        failed = client.call('execute_modeling_batch', jobId=job_id, stepsJson=json.dumps(failure))
        assert failed['status'] == 'rolled_back', failed
        assert len(failed['steps']) == 2
        assert abs(dimension(client.call('get_model_parameters'), 'Width@HoldingSke')['value']-19) < 1e-6
        latest_job = client.call('get_modeling_job', jobId=job_id)
        verified = next(c['id'] for c in latest_job['checkpoints'] if c['label'] == 'verified-cut')
        client.call('restore_modeling_checkpoint', jobId=job_id, checkpointId=initial)
        assert abs(dimension(client.call('get_model_parameters'), 'Width@HoldingSke')['value']-16) < 1e-6
        client.call('restore_modeling_checkpoint', jobId=job_id, checkpointId=verified)
        sources[0]['value'] = 19
        sources[0]['sourceReference'] = 'acceptance batch resize'
        client.call('set_parameter_sources', sourcesJson=json.dumps(sources))
        delivered = client.call('deliver_modeling_job', jobId=job_id, frontPlaneName='Plane3', cleanupTemporaryFiles=True)
        client.target_path = None
        assert delivered['status'] == 'cleaned', delivered
        assert delivered['cleanupError'] is None
        assert len(delivered['artifacts']) == 6
        for artifact in delivered['artifacts']:
            assert Path(artifact['path']).stat().st_size > 0, artifact
        assert not Path(delivered['directory'], '.work').exists()
        cleanup = client.call('cleanup_modeling_job', jobId=job_id, dryRun=True)
        assert cleanup['files'] == []
        assert digest(gear_path) == source_hash
        assert digest(template['path']) == template_hash
        if original_hash:
            assert digest(original_path) == original_hash
        report.update(status='passed', job=delivered, sourcePreserved=True, templatePreserved=True,
                      originalDocumentPreserved=True, rollbackVerified=True)
        print('PASS: all 18 automation tools available; isolated generation, parameter editing, batch cut, rollback, delivery and cleanup verified', flush=True)
    except Exception as error:
        report.update(status='failed', error=str(error))
        raise
    finally:
        if isinstance(original, dict) and original.get('Path'):
            try:
                client.call('open_document', path=original['Path'])
            except Exception as error:
                report['restoreOriginalError'] = str(error)
        report['calls'] = client.calls
        (output / 'acceptance-report.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
        client.close()


if __name__ == '__main__':
    main()
