// Organization administration (FR-CON-004, spec 001): create, owner invitation, configuration import and export, reserved slugs, rename.
// The server decides what is allowed. An owner's address is sent and never shown back.
import { useEffect, useState, type FormEvent, type ReactNode } from "react";
import { useApi } from "./OrganizationSafeguards.js";

type Common = Parameters<typeof useApi>[0];
type Slug = { slug: string; reason: string; reservedUntil?: string };

function Field(props: { label: string; value: string; onChange: (v: string) => void; type?: string }): ReactNode {
  return (
    <label>
      {props.label}
      <input type={props.type ?? "text"} value={props.value} required onChange={(e) => props.onChange(e.target.value)} autoComplete="off" />
    </label>
  );
}

export function CreateOrganization(props: Common & { created: () => void }): ReactNode {
  const { client, change, messages } = useApi(props);
  const empty = { name: "", slug: "", primaryHostname: "", ownerEmail: "" };
  const [form, setForm] = useState(empty);
  const set = (k: keyof typeof empty) => (v: string) => setForm((f) => ({ ...f, [k]: v }));

  async function submit(event: FormEvent): Promise<void> {
    event.preventDefault();
    const key = crypto.randomUUID();
    const done = await change(
      () => client.POST("/admin/v1/organizations", { params: { header: { "Idempotency-Key": key } }, body: form }),
      "Organization requested; it appears as Provisioning until ready.",
    );
    if (done) {
      setForm(empty);
      props.created();
    }
  }

  return (
    <form aria-labelledby="create-organization" onSubmit={(e) => void submit(e)}>
      <h3 id="create-organization">New organization</h3>
      {messages}
      <Field label="Name" value={form.name} onChange={set("name")} />
      <Field label="Slug" value={form.slug} onChange={set("slug")} />
      <Field label="Hostname" value={form.primaryHostname} onChange={set("primaryHostname")} />
      <Field label="First owner's email" value={form.ownerEmail} onChange={set("ownerEmail")} type="email" />
      <button type="submit">Create organization</button>
    </form>
  );
}

export function OwnerInvitation(props: Common & { organization: { id: string; name: string }; close: () => void }): ReactNode {
  const { client, change, messages } = useApi(props);
  const [email, setEmail] = useState("");
  const params = { path: { organizationId: props.organization.id } };
  return (
    <form
      aria-labelledby="owner-invitation"
      onSubmit={(e) => {
        e.preventDefault();
        void change(() => client.PUT("/admin/v1/organizations/{organizationId}/owner-invitation", { params, body: { ownerEmail: email } }), "Invitation on its way.").then((done) => done && setEmail(""));
      }}
    >
      <h3 id="owner-invitation">Owner invitation: {props.organization.name}</h3>
      {messages}
      <button type="button" onClick={() => void change(() => client.POST("/admin/v1/organizations/{organizationId}/owner-invitation:resend", { params }), "Invitation on its way.")}>
        Resend the invitation
      </button>
      <Field label="New owner address" value={email} onChange={setEmail} type="email" />
      <button type="submit">Send to this address</button>
      <button type="button" onClick={props.close}>
        Close
      </button>
    </form>
  );
}

/** A check first; creating needs the same document and an owner. */
export function ImportOrganization(props: Common & { created: () => void }): ReactNode {
  const { client, change, messages } = useApi(props);
  const [text, setText] = useState("");
  const [owner, setOwner] = useState("");
  const [diff, setDiff] = useState<string | null>(null);
  const [invalid, setInvalid] = useState(false);

  async function run(dryRun: boolean): Promise<void> {
    let document: unknown;
    try {
      document = JSON.parse(text) as unknown;
      setInvalid(false);
    } catch {
      setInvalid(true);
      return;
    }
    // The document is the server's to validate; the type here is the generated one.
    const body = { document, dryRun, ...(dryRun ? {} : { ownerEmail: owner }) } as Parameters<typeof client.POST<"/admin/v1/organizations:import", never>>[1] extends { body: infer B } ? B : never;
    const done = await change(() => client.POST("/admin/v1/organizations:import", { body }), dryRun ? "Checked; nothing was created." : "Organization imported.");
    if (!done) return;
    setDiff(JSON.stringify((done.data as { diff: unknown }).diff, null, 2));
    if (!dryRun) props.created();
  }

  return (
    <form
      aria-labelledby="import-organization"
      onSubmit={(e) => {
        e.preventDefault();
        void run(false);
      }}
    >
      <h3 id="import-organization">Import an organization</h3>
      {messages}
      {invalid && <p role="alert">That is not valid JSON.</p>}
      <label>
        Configuration (JSON)
        <textarea rows={8} value={text} required onChange={(e) => { setText(e.target.value); setDiff(null); }} />
      </label>
      <button type="button" onClick={() => void run(true)}>
        Check without creating
      </button>
      {diff !== null && (
        <>
          <pre tabIndex={0}>{diff}</pre>
          <Field label="Owner's email" value={owner} onChange={setOwner} type="email" />
          <button type="submit">Create from this configuration</button>
        </>
      )}
    </form>
  );
}

/** The server replaces the whole list; a save names the version read and is refused if someone else saved meanwhile. */
export function ReservedSlugs(props: Common): ReactNode {
  const { client, change, fail, messages } = useApi(props);
  const [slugs, setSlugs] = useState<Slug[] | null>(null);
  const [version, setVersion] = useState("");
  const [slug, setSlug] = useState("");
  const [reason, setReason] = useState("");

  useEffect(() => {
    void (async () => {
      try {
        const { data, error, response } = await client.GET("/admin/v1/reserved-slugs", {});
        if (data !== undefined) {
          setSlugs(data.items as Slug[]);
          setVersion(response.headers.get("etag") ?? "");
        } else fail(error, response.status);
      } catch {
        fail(null, 0);
      }
    })();
  }, [client, fail]);

  return (
    <section aria-labelledby="reserved-slugs">
      <h3 id="reserved-slugs">Reserved slugs</h3>
      {messages}
      {slugs !== null && (
        <>
          <ul>
            {slugs.map((s) => (
              <li key={s.slug}>
                <code>{s.slug}</code>: {s.reason}{" "}
                <button type="button" aria-label={`Remove ${s.slug}`} onClick={() => setSlugs(slugs.filter((x) => x !== s))}>
                  Remove
                </button>
              </li>
            ))}
          </ul>
          <form
            onSubmit={(e) => {
              e.preventDefault();
              setSlugs([...slugs.filter((x) => x.slug !== slug), { slug, reason }]);
              setSlug("");
              setReason("");
            }}
          >
            <Field label="Slug to reserve" value={slug} onChange={setSlug} />
            <Field label="Why it is reserved" value={reason} onChange={setReason} />
            <button type="submit">Add to the list</button>
          </form>
          <button
            type="button"
            onClick={() =>
              void change(() => client.PUT("/admin/v1/reserved-slugs", { params: { header: { "If-Match": version } }, body: slugs }), "Reserved slugs saved.").then(
                (done) => done && setVersion(done.response.headers.get("etag") ?? version),
              )
            }
          >
            Save reserved slugs
          </button>
        </>
      )}
    </section>
  );
}

/** Rename and export are for the organization of the request only. */
export function OwnOrganization(props: Common & { organizationId: string; canRename: boolean; canExport: boolean }): ReactNode {
  const { organizationId, canRename, canExport } = props;
  const { client, change, fail, messages } = useApi(props);
  const [name, setName] = useState<string | null>(null);
  const [etag, setEtag] = useState("");
  const [exported, setExported] = useState<string | null>(null);
  const path = { organizationId };

  useEffect(() => {
    if (!canRename) return;
    void (async () => {
      try {
        const { data, error, response } = await client.GET("/admin/v1/organizations/{organizationId}", { params: { path: { organizationId } } });
        if (data !== undefined) {
          setName(data.name);
          setEtag(response.headers.get("etag") ?? "");
        } else fail(error, response.status);
      } catch {
        fail(null, 0);
      }
    })();
  }, [client, organizationId, canRename, fail]);

  if (!canRename && !canExport) return null;
  return (
    <section aria-labelledby="own-organization">
      <h2 id="own-organization">Organization</h2>
      {messages}
      {name !== null && (
        <form
          onSubmit={(e) => {
            e.preventDefault();
            void change(() => client.PATCH("/admin/v1/organizations/{organizationId}", { params: { path, header: { "If-Match": etag } }, body: { name } }), "Organization renamed.").then(
              (done) => done && setEtag(done.response.headers.get("etag") ?? etag),
            );
          }}
        >
          <Field label="Organization name" value={name} onChange={setName} />
          <button type="submit">Rename organization</button>
        </form>
      )}
      {canExport && (
        <button
          type="button"
          onClick={() =>
            void change(() => client.POST("/admin/v1/organizations/{organizationId}/config:export", { params: { path } }), "Exported. It holds no secrets or users.").then(
              (done) => done && setExported(JSON.stringify(done.data, null, 2)),
            )
          }
        >
          Export configuration
        </button>
      )}
      {exported !== null && (
        <label>
          Exported configuration
          <textarea rows={10} readOnly value={exported} />
        </label>
      )}
    </section>
  );
}
