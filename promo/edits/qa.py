from scan import *
for name,nums in [('Protest',[110,127,128,137,138,139,140,159,178,191,201,207,242,258,276,310]),('Conexy',[124,126,146,165,166,181,182,263,319,338,436,493,522,526,540,570])]:
 v=c.VideoCapture(name+'.mp4');a=[];print(name,v.get(7))
 for j in nums:
  v.set(1,j);f=v.read()[1];a.append(c.resize(f[262:762] if name=='Protest' else f,(180,160)))
 c.imwrite(name+'.jpg',np.vstack([np.hstack(a[k:k+4]) for k in range(0,len(a),4)]))
c.imwrite('g.jpg',c.resize(c.imread('graph.png')[295:1750],(520,657),interpolation=c.INTER_AREA))
