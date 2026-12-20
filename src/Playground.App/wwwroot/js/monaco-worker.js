// Same-origin Monaco worker bootstrap (a data: worker would not carry the session cookie).
self.MonacoEnvironment = { baseUrl: self.location.origin + '/lib/monaco/' };
importScripts(self.location.origin + '/lib/monaco/vs/base/worker/workerMain.js');
