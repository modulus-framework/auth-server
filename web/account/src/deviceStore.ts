// The device keys this browser holds. The sign-in page's device step (spec 009, FR-SES-007) makes them non-exportable and keeps them in IndexedDB on the organization's
// origin, one per person, under the person's id. They can sign and cannot be read out. Kept apart from deviceKey.ts so that tests can stand in for the database.
export interface StoredDeviceKey {
  userId: string;
  pair: CryptoKeyPair;
}

const done = <T>(request: IDBRequest<T>): Promise<T> =>
  new Promise((resolve, reject) => {
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
  });

export async function readDeviceKeys(): Promise<StoredDeviceKey[]> {
  // Same name, version and store as the sign-in page, so that whichever opens it first leaves it usable for the other.
  const opening = indexedDB.open("synvro-device", 1);
  opening.onupgradeneeded = () => opening.result.createObjectStore("keys");
  const db = await done(opening);
  try {
    const store = db.transaction("keys").objectStore("keys");
    const [ids, pairs] = await Promise.all([done(store.getAllKeys()), done(store.getAll() as IDBRequest<CryptoKeyPair[]>)]);
    return pairs.map((pair, i) => ({ userId: String(ids[i]), pair }));
  } finally {
    db.close();
  }
}
