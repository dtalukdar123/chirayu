"""CI only: item-master medicines in the prescription search."""
import os, sys, json
sys.path.insert(0, os.path.dirname(__file__))
from cilib import sql, call, check, FAILS  # noqa
tok = call("POST", "/api/auth/login", {"username": "admin", "password": os.environ["ADMIN_PW"]})["token"]
cat = call("GET", "/api/scm/categories", token=tok)
cat = [x for x in cat if x.get("itemType") == "DRUG"][0]
grp = sql("SELECT TOP 1 GroupId FROM scm.ItemGroup WHERE IsActive = 1 ORDER BY GroupId")[0]
item = call("POST", "/api/scm/items", {"name": "Zoloquix 650 Tablet", "genericName": "Paracetamol (650mg)", "categoryId": cat["id"], "itemGroupId": grp,
    "purchaseUom": "STRIP", "packSize": 15, "issueUom": "TAB", "gstPercent": 5, "formCode": "TAB", "strength": "650mg", "routeCode": "ORAL",
    "itemStatus": "ACTIVE", "batchControl": True, "expiryControl": True, "isSaleable": True}, tok)
print("item", item.get("code"), item.get("id"))
r = call("GET", "/api/emr/drugs?q=zoloq", token=tok)
check("not in plain drug search", not any(x["name"].startswith("Zoloquix") for x in r))
r = call("GET", "/api/emr/drugs?items=1&q=zoloq", token=tok)
print(json.dumps(r)[:400])
hit = [x for x in r if x["name"] == "Zoloquix 650 Tablet"]
check("item in prescription search", hit and hit[0]["id"] == 0 and hit[0]["itemId"] == item["id"], r)
d = call("POST", f"/api/emr/drugs/from-item?itemId={item['id']}", {}, tok)
print("drug", d)
check("drug made", d["id"] > 0 and d["generic"] == "Paracetamol (650mg)" and d["form"] in ("TAB", None) and d["defaultRoute"] in ("ORAL", None), d)
check("item linked", sql(f"SELECT DrugId FROM scm.Item WHERE ItemId = {item['id']}")[0] == d["id"])
d2 = call("POST", f"/api/emr/drugs/from-item?itemId={item['id']}", {}, tok)
check("same drug again", d2["id"] == d["id"])
r = call("GET", "/api/emr/drugs?items=1&q=zoloq", token=tok)
check("now a drug, once", len([x for x in r if x["name"] == "Zoloquix 650 Tablet"]) == 1 and r[0]["id"] == d["id"], r)
r = call("GET", "/api/emr/drugs?items=1&q=para", token=tok)
print("para:", [(x["name"], x["id"], x.get("itemId")) for x in r][:12])
if FAILS: sys.exit("FAILED: " + ", ".join(FAILS))
print("ALL PASS")
