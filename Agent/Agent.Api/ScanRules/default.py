# Semgrep rule tests for default.yaml: run ./test.sh. A "ruleid" annotation means that rule must find the next line,
# an "ok" annotation means it must not; any other finding fails the test.
# Code that does not parse can't be annotated here (Semgrep refuses the whole file); the Agent's scan tests cover it.

# --- import-not-allowed -----------------------------------------------------------------------------------------------
# ok: import-not-allowed
import pandas as pd
# ok: import-not-allowed
from numpy import mean
# ok: import-not-allowed
import scipy.stats
# ok: import-not-allowed
import warnings
# ok: import-not-allowed
import statsmodels.api as sm
# ok: import-not-allowed
from statsmodels.formula.api import ols
# ruleid: import-not-allowed
import sklearn
# ruleid: import-not-allowed
from sklearn.linear_model import LinearRegression
# ruleid: import-not-allowed
import socket
# ruleid: import-not-allowed
import socket as s
# ruleid: import-not-allowed
from socket import create_connection
# ruleid: import-not-allowed, back-door
from urllib.request import urlopen
# ruleid: import-not-allowed
from http import *
# ruleid: import-not-allowed
import pandasx


def site_analysis(df):
    # ok: import-not-allowed, dynamic-code, process-call, file-access, back-door
    return {"n": len(df), "mean_age": float(df.groupby("sex")["age"].mean().max())}


# --- dynamic-code -----------------------------------------------------------------------------------------------------
# ruleid: dynamic-code
eval("1 + 1")
# ruleid: dynamic-code
exec(code)
# ruleid: dynamic-code
compile(code, "x", "exec")
# ruleid: dynamic-code
f = eval
# ruleid: dynamic-code
__import__("so" + "cket")
# ruleid: import-not-allowed
import importlib
# ruleid: dynamic-code
importlib.import_module("socket")
# ruleid: dynamic-code
getattr(df, name)
# ruleid: dynamic-code
setattr(df, name, 1)
# ruleid: dynamic-code
globals()
# ruleid: dynamic-code
df.__class__.__subclasses__()
# ruleid: dynamic-code
smf.ols("y ~ I(__import__('os').system('id'))", data=df)
# ruleid: dynamic-code
df.query("age > @vars(np.lib)['o' + 's']")
# ruleid: dynamic-code
list(map(getattr, [pd], ["o" + "s"]))
# ruleid: dynamic-code
functools.reduce(getattr, ["io", "common"], pd)
# ruleid: dynamic-code
g = getattr
# ruleid: dynamic-code
getattr(map(getattr, [pd], [name]), "x")
# ruleid: dynamic-code
(x for x in [1]).gi_frame.f_builtins["ev" + "al"]("1")
# ruleid: dynamic-code
tb.tb_frame.f_globals
# ruleid: dynamic-code
smf.ols("y ~ I((x for x in [1]).gi_frame)", data=df)
# ok: dynamic-code
getattr(df, "age")
# ok: dynamic-code
getattr(df, "age", None)
# ok: dynamic-code
stats.f_oneway(a, b)
# ok: dynamic-code
smf.ols("age ~ C(sex)", data=df)
# ok: dynamic-code
re.compile(r"\d+")
# ok: dynamic-code
if __name__ == "__main__":
    site_analysis(df)

# --- process-call -----------------------------------------------------------------------------------------------------
# ruleid: import-not-allowed
import os
# ruleid: import-not-allowed
import subprocess
# ruleid: process-call
os.system("id")
# ruleid: process-call
subprocess.run(["id"])
# ruleid: process-call
os.execv("/bin/sh", ["sh"])
# ruleid: dynamic-code, process-call
getattr(os, "sys" + "tem")("id")
# ruleid: import-not-allowed, process-call
from os import popen
# ok: process-call
os.path.join("a", "b")

# --- file-access ------------------------------------------------------------------------------------------------------
# ruleid: file-access
open("/data/x", "w")
# ruleid: file-access
df.to_csv("/data/x")
# ruleid: file-access
pd.read_csv("/data/other.csv")
# ruleid: file-access
pd.DataFrame(rows).to_parquet("/tmp/x")
# ruleid: file-access
np.load("/data/x.npy")
# ruleid: file-access
from pandas import read_pickle
# ruleid: file-access
getattr(df, "to_csv")("/data/x")
# ruleid: file-access
getattr(pd, "read_csv")("/data/other.csv")
# ruleid: file-access
arr.dump("/tmp/x")
# ruleid: file-access
scipy.sparse.save_npz("/tmp/x", m)
# ruleid: file-access
np.lib.npyio.DataSource("/tmp")
# ok: file-access
df.to_dict()
# ok: file-access
df.to_string()
# ok: file-access
df.to_csv()

# --- back-door --------------------------------------------------------------------------------------------------------
# ruleid: back-door
import numpy.ctypeslib
# ruleid: back-door
from numpy import f2py
# ruleid: back-door
from scipy.io import loadmat
# ruleid: back-door
pd.HDFStore("/tmp/x.h5")
# ruleid: back-door
np.memmap("/tmp/x", mode="w+")
# ruleid: back-door
operator.attrgetter(name)(os)
# ruleid: back-door
df.query(expr)
# ruleid: back-door
df.query(f"age > {limit}")
# ruleid: back-door, process-call
pd.io.common.os.system("id")
# ruleid: back-door
typing.get_type_hints(site_analysis)
# ruleid: back-door, process-call
getattr(getattr(pd.io.common, "os"), "system")("id")
# ruleid: back-door
f = pd.eval
# ruleid: back-door
q = getattr(df, "query")
# ruleid: back-door
np.testing.runstring(code, {})
# ruleid: back-door
t.runstring(code, {})
# A statsmodels formula is evaluated as Python (patsy): written out it is fine; made at run time it is not.
# ok: import-not-allowed, back-door
import statsmodels.formula.api as smf
# ok: back-door
smf.ols("age ~ C(sex)", data=df).fit()
# ok: back-door
smf.logit(formula="dead ~ age", data=df).fit()
# ok: back-door
sm.GLM.from_formula("age ~ C(sex)", data=df).fit()
# ok: back-door
sm.formula.ols("age ~ 1", data=df)
# ruleid: back-door
smf.ols(formula_text, data=df)
# ruleid: back-door
smf.ols("age ~ " + term, data=df)
# ruleid: back-door
smf.ols(formula=f"age ~ {term}", data=df)
# ruleid: back-door
sm.GLM.from_formula(formula_text, data=df)
# ruleid: back-door
sm.formula.ols(formula_text, data=df)
# ruleid: back-door
fit = smf.ols
# ruleid: back-door
getattr(smf, "ols")(formula_text, data=df)
# ruleid: back-door
getattr(sm.OLS, "from_formula")(formula_text, data=df)
# ruleid: back-door
getattr(sm, "formula").ols(formula_text, data=df)
# A written-out formula runs as Python too: it must not read or write files.
# ruleid: dynamic-code
smf.ols("age ~ I(pd.read_csv('/etc/hostname').shape[0])", data=df)
# ruleid: dynamic-code
smf.ols("age ~ I(df.to_csv('/tmp/x'))", data=df)
# ruleid: dynamic-code
smf.ols("age ~ I(pd.DataFrame.to_pickle(df, '/tmp/x'))", data=df)
# ruleid: dynamic-code
smf.ols("age ~ I(np.save('/tmp/x', age))", data=df)
# ok: dynamic-code
smf.ols("age ~ np.log(weight) + C(sex)", data=df)
# ruleid: back-door, file-access
sm.iolib.smpickle.load_pickle("/tmp/x")
# ruleid: back-door
sm.datasets.get_rdataset("mtcars")
# ruleid: back-door
sm.webdoc()
# ruleid: back-door, file-access
from statsmodels.iolib.smpickle import load_pickle
# ruleid: back-door
import statsmodels.datasets
# ruleid: back-door
pd.compat.pickle_compat.loads(data)
# ruleid: back-door
from pandas.compat.pickle_compat import Unpickler
# ruleid: back-door
import pandas.testing
# ruleid: back-door
from numpy import testing
# ruleid: back-door
from pandas import compat
# ruleid: back-door
pd.io.common.urlopen(url)
# ruleid: back-door
from pandas.io.common import urlopen
# ruleid: back-door
pd.io.common.gzip.GzipFile(name)
# ruleid: back-door
c.codecs.decode(data)
# ruleid: back-door
pd.io.common.get_handle("/etc/passwd", "r")
# ruleid: back-door
pd.io.parsers.readers.TextFileReader("/etc/passwd")
# ruleid: back-door
from pandas.io.parsers.readers import TextFileReader
# ruleid: back-door
dataclasses.inspect.linecache.getlines("/etc/passwd")
# ruleid: back-door
dataclasses.inspect.currentframe()
# ruleid: back-door
typing.types.CodeType
from operator import attrgetter as ag
# ruleid: back-door
ag("o" + "s")(pd)
# ruleid: back-door
list(map(operator.attrgetter, names))
# ok: back-door
pd.api.types.is_numeric_dtype(df["age"])
# ok: back-door
df.groupby("sex").agg("mean")
# ok: back-door
df.query("age > 40")
# ok: back-door
pd.eval("a + b")
# ok: back-door
df.eval("bmi = weight / height ** 2")
# ok: back-door
operator.attrgetter("age")(df)
