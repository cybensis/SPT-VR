# A food's hands animation as the game ships it: its container (UsePrefab), the dependency bundles that hold its clips, the
# controller's states on each layer with the clip each plays, and Tarkov's own animation events per state (the container's
# AnimatorControllerStaticData, reached through each state's AnimationEventsStateBehaviour.EventsListId).
import json, os
import UnityPy

BUNDLES = os.environ.get('SPTVR_BUNDLES', 'F:/SPT4.1/EscapeFromTarkov_Data/StreamingAssets/Windows/')
ITEMS = os.environ.get('SPTVR_ITEMS', 'F:/SPT4.1/SPT_Runtime/SPT_Data/database/templates/items.json')

_manifest = None
def manifest():
    global _manifest
    if _manifest is None:
        _manifest = json.load(open(BUNDLES + 'Windows.json', encoding='utf-8'))
    return _manifest

def foods():
    items = json.load(open(ITEMS, encoding='utf-8'))
    parents = {key: value['_name'] for key, value in items.items() if value.get('_name') in ('Food', 'Drink')}
    result = []
    for key, value in items.items():
        if value.get('_parent') in parents:
            props = value['_props']
            use = (props.get('UsePrefab') or {}).get('path')
            if use:
                result.append(dict(id=key, name=value['_name'], kind=parents[value['_parent']], container=use))
    return result

def signed(value):
    value = int(value) & 0xffffffff
    return value - 0x100000000 if value >= 0x80000000 else value

def data(value):
    return value.get('data', value) if isinstance(value, dict) else value

def load(container):
    # The container plus the clip-holding bundles it depends on (usable items and the shared animation sets)
    # (the shared animation sets hold ~14k generic hand clips; the eating clips are all in usable_items)
    deps = [dep for dep in manifest().get(container, {}).get('Dependencies', []) if '/usable_items/' in dep]
    return UnityPy.load(*[BUNDLES + path for path in [container] + deps])

def clipIndex(env):
    # (cab file name lower, path id) -> clip object reader
    index = {}
    for objectReader in env.objects:
        if objectReader.type.name == 'AnimationClip':
            index[(objectReader.assets_file.name.lower(), objectReader.path_id)] = objectReader
    return index

def clipKey(assetsFile, pointer):
    cab = assetsFile.name.lower() if pointer.m_FileID == 0 else assetsFile.externals[pointer.m_FileID - 1].path.split('/')[-1].lower()
    return (cab, pointer.m_PathID)

def controllerStates(env, clips):
    # layer index -> list of dict(fullPathHash, nameHash, clips=[clip names]) for the container's AnimatorController
    for objectReader in env.objects:
        if objectReader.type.name != 'AnimatorController':
            continue
        controller = objectReader.read()
        clipNames = []
        for pointer in controller.m_AnimationClips:
            reader = clips.get(clipKey(objectReader.assets_file, pointer))
            clipNames.append(reader.peek_name() if reader else None)
        tree = objectReader.read_typetree()
        layers = []
        machines = [data(machine) for machine in tree['m_Controller']['m_StateMachineArray']]
        for layerIndex, layer in enumerate(tree['m_Controller']['m_LayerArray']):
            layer = data(layer)
            machine = machines[layer['m_StateMachineIndex']]
            states = []
            for state in machine['m_StateConstantArray']:
                state = data(state)
                leaves = []
                for blendTree in state['m_BlendTreeConstantArray']:
                    for node in data(blendTree)['m_NodeArray']:
                        node = data(node)
                        if not node.get('m_ChildIndices') and node.get('m_ClipID', -1) >= 0:
                            leaves.append(clipNames[node['m_ClipID']] if node['m_ClipID'] < len(clipNames) else None)
                states.append(dict(fullPathHash=signed(state['m_FullPathID']), nameHash=state['m_NameID'], clips=leaves, speed=state.get('m_Speed')))
            layers.append(states)
        return controller.m_Name, layers, clipNames
    return None, [], []

def stateEvents(env):
    # state full path hash -> (state full name, [events]) from the container's AnimatorControllerStaticData
    staticData = None
    behaviours = []
    for objectReader in env.objects:
        if objectReader.type.name != 'MonoBehaviour':
            continue
        try:
            tree = objectReader.read_typetree()
        except Exception:
            continue
        if '_stateHashToEventsCollection' in tree:
            staticData = tree
        elif 'FullNameHash' in tree and 'EventsListId' in tree:
            behaviours.append(tree)
    result = {}
    if staticData is None:
        return result
    lists = staticData['_stateHashToEventsCollection']
    for behaviour in behaviours:
        index = behaviour['EventsListId']
        events = []
        if 0 <= index < len(lists):
            for event in lists[index]['_animationEvents']:
                parameter = event['Parameter']
                value = {0: None, 1: parameter['IntParam'], 2: parameter['FloatParam'], 3: parameter['StringParam'], 4: parameter['BoolParam']}.get(parameter['ParamType'])
                events.append(dict(time=event['_time'], name=event['_functionName'], value=value, enabled=bool(event['Enabled'])))
        result[signed(behaviour['FullNameHash'])] = (behaviour['FullName'], events)
    return result
