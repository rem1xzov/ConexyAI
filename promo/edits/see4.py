from scan import *
v=c.VideoCapture(path(9));a=[]
for j in [99,104,121,123,136,172,211,235,251,277,290,324,370,388,404,420,444,462,482,504]:
 v.set(1,j);f=v.read()[1];a.append(c.resize(f,(238,238),interpolation=c.INTER_AREA))
c.imwrite('orig4.jpg',np.vstack([np.hstack(a[k:k+5]) for k in range(0,len(a),5)]))
