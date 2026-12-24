# Every food's eating data from the game's own files (Tools/gen_food; no in-game recon): its animator states with the clip and
# Tarkov's events each plays, the rigid holds of its parts in either palm (the grips), the opening palm's path around the held
# part, the parts that move while it opens, and where the food meets the mouth. Frames are the animation rig's palms
# (Base HumanLPalm / RPalm) and the held part's own bone, as the runtime uses them.
# The runtime's part of it goes to Assets/FoodData.json (EatingInteractionController.Data reads it).
# usage: gen_foods.py [out.json] [template id ...]
import sys, os, json, math
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import numpy as np
import food_assets as fa, food_fk as fk

STEP = 1 / 60                   # s between samples
HOLD_POSITION = 0.004           # m a frame: still in the palm
HOLD_TURN = 4.0                 # deg a frame
HOLD_MIN_FRAMES = 8
PATH_KEYS = 24
SKIP = ('Base Human', 'Camera_animated', 'Bend_Goal', 'weapon_', 'MuzzleJet', 'fireport', 'shellport', 'smokeport', 'patron_in_weapon',
        'aim_camera', 'mod_muzzle', 'muzzleflash', 'HeatHaze', 'prop_bone', 'mod_aim')

# The part the runtime holds for each food (FoodDef.rootName): the open and reach paths are measured from it
RUNTIME_ROOTS = {
    '57347d7224597744596b4e72': 'saira_root', '5673de654bdc2d180f8b456d': 'saira_root', '57347d5f245977448b40fa81': 'saira_root',
    '57347d9c245977448b40fa85': 'saira_root', '57347da92459774491567cf5': 'saira_root', '57347d692459774491567cf1': 'saira_root',
    '57347d8724597744596b4e76': 'saira_root', '5734773724597737fd047c14': 'saira_root', '656df4fec921ad01000481a2': 'pack_CAT',
    '5bc9c29cd4351e003562b8a3': 'sprats_root', '544fb6cc4bdc2d34748b456e': 'item_slickers_LOD0', '5751487e245977207e26a315': 'bone_upakovka',
    '57347d3d245977448f7b7f61': 'bone_upakovka', '57347d90245977448f7b7f65': 'bone_upakovka', '5448ff904bdc2d6f028b456e': 'pack_CAT',
    '57505f6224597709a92585a9': 'item_alyonka_LOD0', '65815f0e647e3d7246384e14': 'pack_root', '59e3577886f774176a362503': 'item_sugar_box',
    '590c5d4b86f774784e1b9c45': 'IFR_CAT', '590c5f0d86f77413997acfab': 'mre_CAT', '57514643245977207f2c2d09': 'tc_root',
    '60b0f93284c20f0feb453da7': 'tc_root', '5751435d24597720a27126d1': 'tc_root', '575062b524597720a31c09a1': 'tc_root',
    '5751496424597720a27126da': 'hr_root', '544fb62a4bdc2dfb738b4568': 'tetrapak_root', '575146b724597720a27126d5': 'tetrapak_root',
    '57513f07245977207e26a311': 'juice_root', '57513fcc24597720a31c09a6': 'juice_root', '57513f9324597720a7128161': 'juice_root',
    '62a09f32621468534a797acb': 'mod_item', '60098b1705871270cd5352a1': 'mod_item', '5d40407c86f774318526545a': 'mod_item',
    '614451b71e5874611e2c7ae5': 'mod_item', '5d403f9186f7743cac3f229b': 'mod_item', '5e8f3423fd7471236e6e3b64': 'mod_item',
    '5c0fa877d174af02a012e1cf': 'fb_root', '5d1b376e86f774252519444e': 'mod_item', '5d1b33a686f7742523398398': 'mod_item',
    '5448fee04bdc2dbc018b4567': 'mod_item', '5bc9b156d4351e00367fbce9': 'mayo_root', '635a758bfefc88a93f021b8a': 'bone_item_food_sausage',
    # WTT Content Backport's
    '67586b7e49c2fa592e0d8ed9': 'salad_root', '69774bb0a247161ff1068335': 'saira_root', '6a3532423ec9d7082a05d430': 'item_food_root',
    '6a35322b81d315afe1018ef3': 'bone_item_food_item', '6a3557f841667bc4bb00fea4': 'fb_root',
}
PATH_STATES = ('Hands.OUT TO USE', 'Hands.USE')   # the open (USE on the bars) and the reach into a bag
RUNTIME_PATH_KEYS = 48

def r(value, digits=4): return [round(float(v), digits) for v in value]

def statesOf(env):
    clips = fa.clipIndex(env)
    controllerName, layers, _ = fa.controllerStates(env, clips)
    events = fa.stateEvents(env)
    named = []
    for layerIndex, states in enumerate(layers):
        for state in states:
            name, stateEvents = events.get(state['fullPathHash'], (None, []))
            first = [c for c in state['clips'] if c and not c.endswith('_3rd')]
            named.append(dict(layer=layerIndex, hash=state['fullPathHash'], name=name, clip=first[0] if first else None, events=stateEvents))
    return controllerName, named, clips

def clipReader(env, name):
    for objectReader in env.objects:
        if objectReader.type.name == 'AnimationClip' and objectReader.peek_name() == name:
            return objectReader.read()
    return None

def sampleState(tree, clip, items, palms, camera):
    frames = []
    count = max(2, int(clip.length / STEP) + 1)
    for i in range(count):
        t = i / (count - 1)
        world = clip.pose(t * clip.length)
        frame = dict(t=t, world={})
        for path in items + list(palms.values()) + ([camera] if camera else []):
            p, q, _ = world(path)
            frame['world'][path] = (p, q)
        frames.append(frame)
    return frames

def rel(frame, base, path):
    bp, bq = frame['world'][base]; pp, pq = frame['world'][path]
    return fk.rotate(fk.conj(bq), pp - bp), fk.qmul(fk.conj(bq), pq)

def meanPose(poses):
    positions = np.mean([p for p, _ in poses], axis=0)
    reference = poses[0][1]
    quats = np.array([q if np.dot(q, reference) >= 0 else -q for _, q in poses])
    q = quats.mean(axis=0); q /= np.linalg.norm(q)
    return positions, q

def holdsIn(frames, items, palms, tree):
    # Rigid runs of each part with each palm; each frame's holder = the palm whose run through that frame is longest (a hand
    # hovering still beside a part is rigid with it for a moment too), then frames with the same holder joined into holds.
    def close(a, b): return np.linalg.norm(a[0] - b[0]) <= HOLD_POSITION and fk.angle(a[1], b[1]) <= HOLD_TURN
    holds = []
    for path in items:
        runLength = {}
        relatives = {}
        for side, palm in palms.items():
            relative = [rel(f, palm, path) for f in frames]
            relatives[side] = relative
            lengths = [0] * len(frames)
            start = 0
            for i in range(1, len(frames) + 1):
                if i < len(frames) and close(relative[i], relative[i - 1]):
                    continue
                for j in range(start, i):
                    lengths[j] = i - start
                start = i
            runLength[side] = lengths
        holder = []
        for i in range(len(frames)):
            best = max(palms, key=lambda side: runLength[side][i])
            holder.append(best if runLength[best][i] >= HOLD_MIN_FRAMES else None)
        start = 0
        for i in range(1, len(frames) + 1):
            if i < len(frames) and holder[i] == holder[start]:
                continue
            side = holder[start]
            if side is not None and i - start >= HOLD_MIN_FRAMES:
                position, rotation = meanPose(relatives[side][start:i])
                holds.append(dict(palm=side, part=path, start=round(frames[start]['t'], 3), end=round(frames[i - 1]['t'], 3),
                                  position=r(position), rotation=fk.unityEuler(rotation), quat=r(rotation)))
            start = i
    # The outermost part held: one whose parent is held the same way over the same span is part of it
    def coveredByParent(hold):
        parent = tree.parent.get(hold['part'])
        return any(other['part'] == parent and other['palm'] == hold['palm'] and other['start'] <= hold['start'] + 0.02 and other['end'] >= hold['end'] - 0.02 for other in holds)
    return [hold for hold in holds if not coveredByParent(hold)]

def movingParts(frames, root, items):
    # parts whose pose relative to the held part changes (its lid, a cap beside it, what's taken out of it): how far, how much they
    # turn. Only the top of each moving chain.
    moving = {}
    for path in items:
        if path == root or root.startswith(path + '/'):
            continue
        relative = [rel(f, root, path) for f in frames]
        travel = max(np.linalg.norm(p - relative[0][0]) for p, _ in relative)
        turn = max(fk.angle(q, relative[0][1]) for _, q in relative)
        if travel > 0.005 or turn > 5:
            moving[path] = dict(part=path.split('/')[-1], travel=round(float(travel), 3), turn=round(float(turn), 1))
    return [entry for path, entry in moving.items() if not any(path.startswith(other + '/') for other in moving)]

def openPath(frames, holder, opener, root):
    keys = []
    for i in np.linspace(0, len(frames) - 1, PATH_KEYS).round().astype(int):
        p, q = rel(frames[i], root, opener)
        if keys and np.dot(q, keys[-1][2]) < 0:
            q = -q
        keys.append((frames[i]['t'], p, q))
    return [[round(t, 3)] + r(p, 3) + r(q, 4) for t, p, q in keys]

def fingerPaths(tree, palm):
    side = 'L' if palm.endswith('LPalm') else 'R'
    paths = [palm]
    for finger in range(1, 6):
        path = palm
        for joint in range(1, 4):
            path = f'{path}/Base Human{side}Digit{finger}{joint}'
            if path not in tree.local:
                return None
            paths.append(path)
    return paths

def holdFingers(clip, joints, start, end):
    # The 16 local rotations (palm, then Digit1..3 of each finger) at the hold's most typical frame, as unity eulers: the
    # format the weapon code's finger appliers take
    times = np.linspace(start, end, max(2, int((end - start) * clip.length / STEP) + 1)) * clip.length
    poses = [[clip.localAt(j, time)[1] for j in joints] for time in times]
    def distance(a, b): return sum(fk.angle(x, y) for x, y in zip(a[1:], b[1:]))
    best = min(range(len(poses)), key=lambda i: sum(distance(poses[i], other) for other in poses[::max(1, len(poses) // 24)]))
    return [round(v, 2) for q in poses[best] for v in fk.unityEuler(q)]

def generate(food):
    env = fa.load(food['container'])
    tree = fk.Tree(env)
    controllerName, states, _ = statesOf(env)
    palms = {'L': tree.find('Base HumanLPalm'), 'R': tree.find('Base HumanRPalm')}
    camera = tree.find('Camera_animated')
    weapon = tree.find('weapon')
    if None in palms.values() or weapon is None:
        return dict(id=food['id'], name=food['name'], error='no palms or weapon bone')
    items = [p for p in tree.local if p.startswith(weapon + '/') and not any(s in p.split('/')[-1] for s in SKIP) and p.split('/')[-1] != 'prop']
    out = dict(id=food['id'], name=food['name'], kind=food['kind'], container=food['container'], controller=controllerName, states=[])
    for state in states:
        if not state['name'] or not state['name'].startswith('Hands.') or not state['clip']:
            continue
        reader = clipReader(env, state['clip'])
        if reader is None:
            continue
        clip = fk.Clip(reader, tree)
        frames = sampleState(tree, clip, items, palms, camera)
        joints = {side: fingerPaths(tree, palm) for side, palm in palms.items()}
        entry = dict(name=state['name'], hash=state['hash'], clip=state['clip'], length=round(clip.length, 3),
                     sounds=[[round(e['time'], 3), e['value']] for e in state['events'] if e['name'] == 'Sound' and e['enabled']],
                     events=[[round(e['time'], 3), e['name'], e['value']] for e in state['events'] if e['name'] != 'Sound'],
                     holds=holdsIn(frames, items, palms, tree))
        for hold in entry['holds']:
            if joints[hold['palm']]:
                hold['fingers'] = holdFingers(clip, joints[hold['palm']], hold['start'], hold['end'])
        # Both palms' paths around the part the runtime holds (its open and its reach into a bag), at even times
        runtimeRoot = tree.find(RUNTIME_ROOTS[food['id']], under=weapon) if food['id'] in RUNTIME_ROOTS else None
        if runtimeRoot and state['name'] in PATH_STATES:
            entry['paths'] = {}
            for side, palm in palms.items():
                keys = []
                for i in np.linspace(0, len(frames) - 1, RUNTIME_PATH_KEYS).round().astype(int):
                    p, q = rel(frames[i], runtimeRoot, palm)
                    if keys and np.dot(q, keys[-1][4:8]) < 0:
                        q = -q
                    keys.append([round(frames[i]['t'], 4)] + r(p, 4) + r(q, 4))
                entry['paths'][side] = keys
        # The held part this state opens: the longest hold; the opener = the other palm, if it comes near it
        if entry['holds']:
            # the container: the held part with the most under it, then the longest held
            def subtree(path): return sum(1 for p in items if p.startswith(path + '/'))
            main = max(entry['holds'], key=lambda h: (subtree(h['part']), h['end'] - h['start']))
            other = 'R' if main['palm'] == 'L' else 'L'
            parts = [p for p in items if p == main['part'] or p.startswith(main['part'] + '/')]
            reach = [min(np.linalg.norm(f['world'][palms[other]][0] - f['world'][p][0]) for p in parts) for f in frames]
            if min(reach) < 0.25:
                entry['opener'] = dict(holder=main['palm'], part=main['part'].split('/')[-1], palm=other,
                                       nearest=round(float(min(reach)), 3), nearestAt=round(frames[int(np.argmin(reach))]['t'], 3),
                                       path=openPath(frames, main['palm'], palms[other], main['part']))
            entry['moving'] = movingParts(frames, main['part'], items)
        if camera:
            # the eating hand's nearest pass to the head: the palm's point in the camera's frame
            best = None
            for side, palm in palms.items():
                for f in frames:
                    p, _ = rel(f, camera, palm)
                    if best is None or np.linalg.norm(p) < best[0]:
                        best = (float(np.linalg.norm(p)), side, f['t'], p)
            entry['nearestToHead'] = dict(palm=best[1], at=round(best[2], 3), distance=round(best[0], 3), position=r(best[3], 3))
        out['states'].append(entry)
    return out

def runtimeData(result):
    # What EatingInteractionController.FoodData uses, by template id: each state's hash and length, its sounds, the
    # holds (palm frame, with the finger pose: every hold of at least MIN_HOLD s, and for a part a palm never holds that
    # long its holds of at least SHORT_HOLD s - iskra's cracker slides in the hand as it comes out) and the paths of the
    # palm that doesn't hold the runtime's part (flat t, position, quaternion keys)
    MIN_HOLD, SHORT_HOLD = 0.2, 0.12
    out = {}
    for food in result:
        # no clips read (duck pate: its controller's clips aren't in its bundles) = no entry, so a FoodDef's DataFrom applies
        if 'error' in food or not food['states']:
            continue
        root = RUNTIME_ROOTS.get(food['id'])
        states = [s for s in food['states'] if 'BREAK' not in s['name']]
        holds, paths = [], {}
        def seconds(s, h): return (h['end'] - h['start']) * s['length']
        heldLong = {(h['part'].split('/')[-1], h['palm']) for s in states for h in s['holds'] if seconds(s, h) >= MIN_HOLD}
        for s in states:
            for h in s['holds']:
                part = h['part'].split('/')[-1]
                if seconds(s, h) < (MIN_HOLD if (part, h['palm']) in heldLong else SHORT_HOLD):
                    continue
                holds.append(dict(state=s['name'], palm=h['palm'], part=part, start=h['start'], end=h['end'], position=h['position'],
                                  rotation=h['rotation'], fingers=[round(v, 1) for v in h['fingers']] if h.get('fingers') else None))
            if s.get('paths'):
                rootHolds = [h for h in s['holds'] if h['part'].split('/')[-1] == root]
                holder = max(rootHolds, key=lambda h: h['end'] - h['start'])['palm'] if rootHolds else None
                paths[s['name']] = {side: [v for key in keys for v in [key[0]] + [round(x, 3) for x in key[1:4]] + key[4:8]]
                                    for side, keys in s['paths'].items() if side != holder}
        out[food['id']] = dict(name=food['name'], states={s['name']: s['hash'] for s in states},
                               lengths={s['name']: s['length'] for s in states},
                               sounds={s['name']: [dict(t=t, s=name) for t, name in s['sounds']] for s in states if s['sounds']},
                               holds=holds, paths=paths)
    return out

if __name__ == '__main__':
    outPath = sys.argv[1] if len(sys.argv) > 1 else 'out/foods.json'
    only = set(sys.argv[2:])
    result = []
    for food in fa.foods():
        if only and food['id'] not in only:
            continue
        try:
            result.append(generate(food))
            print(food['name'], 'ok', flush=True)
        except Exception as error:
            result.append(dict(id=food['id'], name=food['name'], error=repr(error)[:200]))
            print(food['name'], 'ERR', repr(error)[:200], flush=True)
    import os
    os.makedirs(os.path.dirname(outPath) or '.', exist_ok=True)
    json.dump(result, open(outPath, 'w'), indent=1)
    print('foods', len(result))
    if not only:
        runtimePath = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', 'Assets', 'FoodData.json')
        json.dump(runtimeData(result), open(runtimePath, 'w'), separators=(',', ':'))
        print('runtime data', os.path.getsize(runtimePath), 'bytes')
