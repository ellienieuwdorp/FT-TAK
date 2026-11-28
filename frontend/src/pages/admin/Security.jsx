// Certificates / PKI page: full CA status + client-certificate management.

import CertificatesPanel from '../../components/CertificatesPanel.jsx';

export default function Security() {
  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Certificates</h1>
        <div className="page-head__sub">PKI &amp; TAK client enrollment</div>
      </div>
      <CertificatesPanel />
    </>
  );
}
