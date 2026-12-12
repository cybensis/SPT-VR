# Every food's eating data from the game's own files (Tools/gen_food; no in-game recon): its animator states with the clip and
# Tarkov's events each plays, the rigid holds of its parts in either palm (the grips), the opening palm's path around the held
# part, the parts that move while it opens, and where the food meets the mouth. Frames are the animation rig's palms
# (Base HumanLPalm / RPalm) and the held part's own bone, as the runtime uses them.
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
        entry = dict(name=state['name'], hash=state['hash'], clip=state['clip'], length=round(clip.length, 3),
                     sounds=[[round(e['time'], 3), e['value']] for e in state['events'] if e['name'] == 'Sound' and e['enabled']],
                     events=[[round(e['time'], 3), e['name'], e['value']] for e in state['events'] if e['name'] != 'Sound'],
                     holds=holdsIn(frames, items, palms, tree))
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
