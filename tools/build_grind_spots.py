"""Beastmaster Helper: levelling spots per level from Teamcraft's monster spawns.

Usage: python3 tools/build_grind_spots.py monsters.json BeastmasterHelper/Data/GrindSpots.json
(monsters.json: ffxiv-teamcraft libs/data/src/lib/json/monsters.json). For each level, the ARR overworld spot
(a 6x6 map-unit patch) with the most non-FATE spawn records 0-3 levels below it and few above level+1.
"""
import json,sys,collections
src=sys.argv[1]; out=sys.argv[2]
d=json.load(open(src))
maps={4:(148,'Central Shroud'),5:(152,'East Shroud'),6:(153,'South Shroud'),7:(154,'North Shroud'),15:(134,'Middle La Noscea'),16:(135,'Lower La Noscea'),17:(137,'Eastern La Noscea'),18:(138,'Western La Noscea'),19:(139,'Upper La Noscea'),20:(140,'Western Thanalan'),21:(141,'Central Thanalan'),22:(145,'Eastern Thanalan'),23:(146,'Southern Thanalan'),24:(147,'Northern Thanalan'),25:(156,'Mor Dhona'),30:(180,'Outer La Noscea'),53:(155,'Coerthas Central Highlands')}
pts=[]
for k,v in d.items():
    for p in v.get('positions',[]):
        if p.get('map') in maps and not p.get('fate'): pts.append((p['map'],p['x'],p['y'],p['level'],int(k)))
cells=collections.defaultdict(list)
C=2.0
for m,x,y,l,k in pts: cells[(m,int(x//C),int(y//C))].append((x,y,l,k))
spots=[]
def w(c): return round(((c-1)*2048/41-1024),1)
for L in range(3,51):
    best=None
    for (m,cx,cy),lst in cells.items():
        # neighbourhood 3x3 cells (~6 map units)
        near=[]
        for dx in (-1,0,1):
            for dy in (-1,0,1): near+=cells.get((m,cx+dx,cy+dy),[])
        good=[p for p in near if L-3<=p[2]<=L]
        bad=[p for p in near if p[2]>L+1]
        kinds=len({p[3] for p in good})
        if len(good)<6 or len(bad)>len(good)//5: continue
        score=len(good)-3*len(bad)
        if best is None or score>best[0]:
            xs=[p[0] for p in good]; ys=[p[1] for p in good]
            best=(score,m,sum(xs)/len(xs),sum(ys)/len(ys),len(good),len(bad),kinds)
    if best:
        _,m,x,y,n,b,kinds=best; t,z=maps[m]
        spots.append({'level':L,'territory':t,'zone':z,'map':m,'mapX':round(x,1),'mapY':round(y,1),'worldX':w(x),'worldZ':w(y),'samples':n})
json.dump(spots,open(out,'w'),indent=1)
for s in spots: print(s['level'],s['zone'],s['mapX'],s['mapY'],s['samples'])
