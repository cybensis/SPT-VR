# Forward kinematics of a Mecanim clip on a container's transform tree (as Tools/gen_reload_holds/clip_pose.py): every transform's
# pose at a time from the clip's curves, the prefab's local pose where the clip has no curve. Mecanim euler = Rz*Ry*Rx.
import math, struct, zlib, bisect
import numpy as np

def qmul(a, b):
    x1, y1, z1, w1 = a; x2, y2, z2, w2 = b
    return np.array([w1*x2 + x1*w2 + y1*z2 - z1*y2, w1*y2 - x1*z2 + y1*w2 + z1*x2, w1*z2 + x1*y2 - y1*x2 + z1*w2, w1*w2 - x1*x2 - y1*y2 - z1*z2])
def conj(q): return np.array([-q[0], -q[1], -q[2], q[3]])
def rotate(q, v): return qmul(qmul(q, np.array([v[0], v[1], v[2], 0.0])), conj(q))[:3]
def axisq(degrees, axis):
    h = math.radians(degrees) / 2
    return np.array([axis[0]*math.sin(h), axis[1]*math.sin(h), axis[2]*math.sin(h), math.cos(h)])
def clipEuler(x, y, z): return qmul(qmul(axisq(z, [0, 0, 1]), axisq(y, [0, 1, 0])), axisq(x, [1, 0, 0]))
def unityEuler(q):
    x, y, z, w = q
    m = np.array([[1-2*(y*y+z*z), 2*(x*y-z*w), 2*(x*z+y*w)], [2*(x*y+z*w), 1-2*(x*x+z*z), 2*(y*z-x*w)], [2*(x*z-y*w), 2*(y*z+x*w), 1-2*(x*x+y*y)]])
    return [round(float(v), 2) for v in np.degrees([math.asin(np.clip(-m[1, 2], -1, 1)), math.atan2(m[0, 2], m[2, 2]), math.atan2(m[1, 0], m[1, 1])]) % 360]
def angle(a, b): return math.degrees(2*math.acos(min(1, abs(float(np.dot(a, b))))))

class Tree:
    # The hands object the game spawns (UsableHandsPrefab._weaponObject, often in a dependency of the container), walked
    # through its children across files
    def __init__(self, env):
        root = None
        for objectReader in env.objects:
            if objectReader.type.name != 'MonoBehaviour':
                continue
            try:
                behaviour = objectReader.read()
                if behaviour.m_Script.read().m_Name == 'UsableHandsPrefab':
                    root = behaviour._weaponObject.read()
                    break
            except Exception:
                continue
        if root is None:
            raise ValueError('no UsableHandsPrefab._weaponObject')
        transform = next(component.read() for component in (getattr(entry, 'component', entry) for entry in root.m_Component)
                         if component.read().__class__.__name__ == 'Transform')
        self.local, self.parent = {}, {}
        def walk(t, prefix):
            for child in t.m_Children:
                try:
                    c = child.read()
                except Exception:
                    continue
                path = c.m_GameObject.read().m_Name if prefix == '' else prefix + '/' + c.m_GameObject.read().m_Name
                p, r, s = c.m_LocalPosition, c.m_LocalRotation, c.m_LocalScale
                self.local[path] = (np.array([p.x, p.y, p.z]), np.array([r.x, r.y, r.z, r.w]), np.array([s.x, s.y, s.z]))
                self.parent[path] = prefix
                walk(c, path)
        walk(transform, '')
        self.byHash = {zlib.crc32(path.encode()) & 0xffffffff: path for path in self.local}

    def find(self, suffix, under=None):
        matches = [p for p in self.local if (p.endswith('/' + suffix) or p == suffix) and (under is None or p.startswith(under))]
        return min(matches, key=len) if matches else None

class Clip:
    def __init__(self, clip, tree):
        self.length = float(clip.m_MuscleClip.m_StopTime)
        owner = []
        for binding in clip.m_ClipBindingConstant.genericBindings:
            path = tree.byHash.get(binding.path)
            count = 4 if (binding.typeID == 4 and binding.attribute == 2) else 3 if (binding.typeID == 4 and binding.attribute in (1, 3, 4)) else 1
            for component in range(count):
                owner.append((path, binding.attribute, component, binding.typeID))
        muscle = clip.m_MuscleClip.m_Clip
        muscle = getattr(muscle, 'data', muscle)
        streamed, dense, constant = muscle.m_StreamedClip, muscle.m_DenseClip, muscle.m_ConstantClip
        series = {}
        raw = struct.pack('<%dI' % len(streamed.data), *streamed.data)
        position = 0
        while position < len(raw):
            time, = struct.unpack_from('<f', raw, position); position += 4
            count, = struct.unpack_from('<I', raw, position); position += 4
            for _ in range(count):
                index, = struct.unpack_from('<I', raw, position); position += 4
                coefficients = struct.unpack_from('<4f', raw, position); position += 16
                if math.isfinite(time) and abs(time) < 1e6:
                    series.setdefault(index, []).append((time, coefficients[3]))
        for frame in range(dense.m_FrameCount):
            time = dense.m_BeginTime + frame / dense.m_SampleRate
            for curve in range(dense.m_CurveCount):
                series.setdefault(streamed.curveCount + curve, []).append((time, dense.m_SampleArray[frame * dense.m_CurveCount + curve]))
        for curve, value in enumerate(constant.data):
            series.setdefault(streamed.curveCount + dense.m_CurveCount + curve, []).append((0.0, value))
        self.curves = {}
        for curve, (path, attribute, component, typeID) in enumerate(owner):
            if path is None or typeID != 4 or curve not in series:
                continue
            points = series[curve]
            self.curves.setdefault(path, {})[(attribute, component)] = ([p[0] for p in points], [p[1] for p in points])
        self.tree = tree

    def value(self, keyed, time):
        times, values = keyed
        index = bisect.bisect_right(times, time)
        if index == 0: return values[0]
        if index >= len(times): return values[-1]
        t0, t1 = times[index - 1], times[index]
        return values[index - 1] if t1 <= t0 else values[index - 1] + (values[index] - values[index - 1]) * (time - t0) / (t1 - t0)

    def localAt(self, path, time):
        pos, rot, scale = [c.copy() for c in self.tree.local[path]]
        curves = self.curves.get(path)
        if curves:
            # rotation curves are either euler (attribute 4) or a quaternion (attribute 2: x, y, z, w), by clip
            euler = [None, None, None]
            quaternion = [None, None, None, None]
            for (attribute, component), keyed in curves.items():
                v = self.value(keyed, time)
                if attribute == 1: pos[component] = v
                elif attribute == 2: quaternion[component] = v
                elif attribute == 3: scale[component] = v
                elif attribute == 4: euler[component] = v
            if all(e is not None for e in euler):
                rot = clipEuler(*euler)
            elif all(c is not None for c in quaternion):
                rot = np.array(quaternion)
                rot /= np.linalg.norm(rot)
        return pos, rot, scale

    def pose(self, time):
        cache = {}
        def world(path):
            if path in cache: return cache[path]
            if path == '':
                result = (np.zeros(3), np.array([0.0, 0.0, 0.0, 1.0]), np.ones(3))
            else:
                pp, pr, ps = world(self.tree.parent[path])
                p, r, s = self.localAt(path, time)
                result = (pp + rotate(pr, ps * p), qmul(pr, r), ps * s)
            cache[path] = result
            return result
        return world

def relative(world, frame, path):
    # path's pose in frame's space: position, rotation
    fp, fr, _ = world(frame); pp, pr, _ = world(path)
    return rotate(conj(fr), pp - fp), qmul(conj(fr), pr)
