from scan import *
v=c.VideoCapture(path(9));a=[]
for j in [104,105,106,107,108,109,110,111,113,115,117,119]:
 v.set(1,j);f=v.read()[1];a.append(c.resize(f[225:495,225:495],(120,120)))
c.imwrite('white4.jpg',np.vstack([np.hstack(a[k:k+6]) for k in (0,6)]))
for j in [204,224,282,357,394,454,480]:
 v.set(1,j);f=v.read()[1];print(j);c.imwrite(str(j)+'a.jpg',np.vstack([f[:70],f[-65:]]))
